using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private const int ParallelMethodThreshold = 256;
        private readonly HashSet<int> staticSpanInitializerTokens = new();

        private void CollectStaticSpanInitializerTokens()
        {
            staticSpanInitializerTokens.Clear();
            if (!allowReflectionTypeTokens) return;

            HashSet<MemberReferenceHandle>? createSpanMembers = null;
            foreach (var handle in metadata.MemberReferences)
            {
                var candidate = metadata.GetMemberReference(handle);
                if (candidate.GetKind() != MemberReferenceKind.Method ||
                    !metadata.StringComparer.Equals(candidate.Name, "CreateSpan") ||
                    !IsFrameworkTypeReference(candidate.Parent, "System.Runtime.CompilerServices", "RuntimeHelpers"))
                    continue;
                createSpanMembers ??= new();
                createSpanMembers.Add(handle);
                staticSpanInitializerTokens.Add(MetadataTokens.GetToken(handle));
            }
            if (createSpanMembers is null) return;

            var specCount = metadata.GetTableRowCount(TableIndex.MethodSpec);
            for (var row = 1; row <= specCount; row++)
            {
                var specHandle = MetadataTokens.MethodSpecificationHandle(row);
                var spec = metadata.GetMethodSpecification(specHandle);
                if (spec.Method.Kind == HandleKind.MemberReference &&
                    createSpanMembers.Contains((MemberReferenceHandle)spec.Method))
                {
                    staticSpanInitializerTokens.Add(MetadataTokens.GetToken(specHandle));
                }
            }
        }

        private void ValidateSingleMethodDefinition(MethodDefinitionHandle handle, HashSet<int> delegateConstructorTokens)
        {
            try
            {
                var method = metadata.GetMethodDefinition(handle);
                decodingDelegateConstructor = ownedDelegateConstructors.Contains(handle);
                try { CheckSignature(DecodeMethod(method.Signature)); }
                finally { decodingDelegateConstructor = false; }
                if (metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name) == "<Module>")
                    throw Invalid("Module initializers and global module methods are unsupported.");
                if (method.RelativeVirtualAddress == 0) return;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                ImmutableArray<Shape> localTypes = [];
                if (!body.LocalSignature.IsNil)
                {
                    var locals = metadata.GetStandaloneSignature(body.LocalSignature);
                    localTypes = CheckLocalSignature(locals);
                }
                foreach (var region in body.ExceptionRegions)
                    if (region.Kind == ExceptionRegionKind.Catch) _ = Type(region.CatchType);
                CheckInstructions(body.GetILBytes()!, delegateConstructorTokens, body.ExceptionRegions, localTypes, handle);
            }
            catch (InvalidDataException error) when (!HasDiagnosticSource(error.Message))
            {
                throw WithMethodContext(error, handle);
            }
        }

        private void PrepopulateDefinitionTypeNames()
        {
            var typeDefCount = metadata.GetTableRowCount(TableIndex.TypeDef);
            for (var row = 1; row <= typeDefCount; row++)
            {
                if (definitionTypeNames[row] is not null) continue;
                try
                {
                    _ = DefinitionTypeName(MetadataTokens.TypeDefinitionHandle(row), 0);
                }
                catch (InvalidDataException)
                {
                    // Leave malformed entries null so workers defer referencing methods to sequential replay,
                    // preserving exact WithMethodContext diagnostics.
                }
            }
        }

        private void ValidateMethodDefinitions(HashSet<int> delegateConstructorTokens)
        {
            CollectStaticSpanInitializerTokens();
            var methodCount = metadata.GetTableRowCount(TableIndex.MethodDef);
            if (methodCount == 0) return;

            var workerCount = methodCount >= ParallelMethodThreshold
                ? Math.Min(Environment.ProcessorCount, 4)
                : 1;
            if (workerCount <= 1)
            {
                for (var row = 1; row <= methodCount; row++)
                    ValidateSingleMethodDefinition(MetadataTokens.MethodDefinitionHandle(row), delegateConstructorTokens);
                return;
            }

            PrepopulateDefinitionTypeNames();

            var chunkSize = (methodCount + workerCount - 1) / workerCount;
            var actualWorkers = (methodCount + chunkSize - 1) / chunkSize;
            var deferredBuckets = new List<int>[actualWorkers];
            var newTypeDefBuckets = new Dictionary<int, int>[actualWorkers];
            var budgetUnitsBuckets = new long[actualWorkers];

            Parallel.For(0, actualWorkers, new ParallelOptions { MaxDegreeOfParallelism = actualWorkers }, workerIndex =>
            {
                var startRow = workerIndex * chunkSize + 1;
                var endRow = Math.Min(methodCount, startRow + chunkSize - 1);
                var deferred = new List<int>();
                var newTypeDefs = new Dictionary<int, int>();

                using var workerPe = new PEReader(backingImage);
                var workerMd = workerPe.GetMetadataReader(MetadataReaderOptions.None);
                var worker = new MethodFastPathWorker(this, workerPe, workerMd, delegateConstructorTokens, newTypeDefs);
                long acceptedBudgetUnits = 0;

                for (var row = startRow; row <= endRow; row++)
                {
                    if (worker.TryValidateMethod(row, out var methodBudgetUnits))
                        acceptedBudgetUnits += methodBudgetUnits;
                    else
                        deferred.Add(row);
                }

                deferredBuckets[workerIndex] = deferred;
                newTypeDefBuckets[workerIndex] = newTypeDefs;
                budgetUnitsBuckets[workerIndex] = acceptedBudgetUnits;
            });

            // 1. Apply the exact cumulative signature budget charged by parallel workers.
            long totalWorkerBudget = 0;
            for (var i = 0; i < actualWorkers; i++)
                totalWorkerBudget += budgetUnitsBuckets[i];
            signatureWork.ChargeUnits(totalWorkerBudget);

            // 2. Collect deferred rows (already sorted within each contiguous worker shard).
            var deferredRows = new List<int>();
            for (var i = 0; i < actualWorkers; i++)
                deferredRows.AddRange(deferredBuckets[i]);

            // 3. Validate any newly referenced own-assembly TypeDefs on the main thread.
            //    If any Demand fails, defer the earliest referencing method so exact WithMethodContext is thrown.
            Dictionary<int, int>? mergedTypeDefs = null;
            for (var i = 0; i < actualWorkers; i++)
            {
                foreach (var kv in newTypeDefBuckets[i])
                {
                    mergedTypeDefs ??= new Dictionary<int, int>();
                    if (!mergedTypeDefs.TryGetValue(kv.Key, out var existingRow) || kv.Value < existingRow)
                        mergedTypeDefs[kv.Key] = kv.Value;
                }
            }
            if (mergedTypeDefs is { Count: > 0 })
            {
                var orderedTypeDefs = new List<(int MethodRow, int TypeDefRow)>(mergedTypeDefs.Count);
                foreach (var kv in mergedTypeDefs)
                    orderedTypeDefs.Add((kv.Value, kv.Key));
                orderedTypeDefs.Sort(static (a, b) =>
                {
                    var cmp = a.MethodRow.CompareTo(b.MethodRow);
                    return cmp != 0 ? cmp : a.TypeDefRow.CompareTo(b.TypeDefRow);
                });
                var needsSort = false;
                for (var i = 0; i < orderedTypeDefs.Count; i++)
                {
                    var (methodRow, typeDefRow) = orderedTypeDefs[i];
                    try
                    {
                        _ = GetTypeFromDefinition(metadata, MetadataTokens.TypeDefinitionHandle(typeDefRow), 0);
                    }
                    catch (InvalidDataException)
                    {
                        deferredRows.Add(methodRow);
                        needsSort = true;
                    }
                }
                if (needsSort)
                    deferredRows.Sort();
            }

            // 4. Replay deferred methods sequentially in exact ascending metadata row order.
            var lastRow = -1;
            for (var i = 0; i < deferredRows.Count; i++)
            {
                var row = deferredRows[i];
                if (row == lastRow) continue;
                lastRow = row;
                ValidateSingleMethodDefinition(MetadataTokens.MethodDefinitionHandle(row), delegateConstructorTokens);
            }
        }

        /// <summary>Thread-local, read-only fast-path scanner for ordinary methods inside a single assembly.
        /// Never mutates shared Inspection state; any complex proof, uncached reference, modifier, or error
        /// immediately sets DeferCurrent so the main thread replays that exact method sequentially.</summary>
        private sealed class MethodFastPathWorker : ISignatureTypeProvider<Shape, object?>
        {
            private static readonly Shape DeferredShape = new("<deferred>", "", false);
            private readonly Inspection owner;
            private readonly PEReader pe;
            private readonly MetadataReader md;
            private readonly HashSet<int> delegateConstructorTokens;
            private readonly Dictionary<int, int> newlyReferencedTypeDefs;
            private readonly HashSet<int> branchTargets = new();
            private int[] instructionStartMarks = [];
            private int instructionStartMarkEpoch;
            private BoundedSignature.WorkBudget currentBudget = new();
            private int currentMethodRow;
            private int depth;
            private int activeSpecificationBytes;
            private bool deferCurrent;

            internal MethodFastPathWorker(
                Inspection owner,
                PEReader pe,
                MetadataReader md,
                HashSet<int> delegateConstructorTokens,
                Dictionary<int, int> newlyReferencedTypeDefs)
            {
                this.owner = owner;
                this.pe = pe;
                this.md = md;
                this.delegateConstructorTokens = delegateConstructorTokens;
                this.newlyReferencedTypeDefs = newlyReferencedTypeDefs;
            }

            internal bool TryValidateMethod(int row, out long chargedUnits)
            {
                chargedUnits = 0;
                currentMethodRow = row;
                deferCurrent = false;
                depth = 0;
                activeSpecificationBytes = 0;
                currentBudget = new BoundedSignature.WorkBudget();

                var handle = MetadataTokens.MethodDefinitionHandle(row);
                if (owner.ownedDelegateConstructors.Contains(handle))
                    return false;

                try
                {
                    var method = md.GetMethodDefinition(handle);
                    BoundedSignature.Check(md, method.Signature, SignatureKind.Method, budget: currentBudget);
                    var sigBlob = md.GetBlobReader(method.Signature);
                    var methodSig = new SignatureDecoder<Shape, object?>(this, md, null).DecodeMethodSignature(ref sigBlob);
                    if (deferCurrent) return false;
                    CheckSignature(methodSig);

                    if (md.StringComparer.Equals(md.GetTypeDefinition(method.GetDeclaringType()).Name, "<Module>"))
                        return false;

                    if (method.RelativeVirtualAddress == 0)
                    {
                        chargedUnits = currentBudget.ChargedUnits;
                        return true;
                    }

                    var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                    if (!body.LocalSignature.IsNil)
                    {
                        var locals = md.GetStandaloneSignature(body.LocalSignature);
                        BoundedSignature.Check(md, locals.Signature, SignatureKind.LocalVariables, budget: currentBudget);
                        _ = locals.DecodeLocalSignature(this, null);
                        if (deferCurrent) return false;
                    }

                    foreach (var region in body.ExceptionRegions)
                    {
                        if (region.Kind == ExceptionRegionKind.Catch)
                        {
                            _ = ResolveEntityType(region.CatchType);
                            if (deferCurrent) return false;
                        }
                    }

                    if (!CheckInstructionsZeroAlloc(body.GetILReader()))
                        return false;

                    chargedUnits = currentBudget.ChargedUnits;
                    return true;
                }
                catch
                {
                    // Any malformed metadata or capability error defers to sequential replay
                    // to preserve exact diagnostics and deterministic first-failure ordering.
                    return false;
                }
            }

            private bool CheckInstructionsZeroAlloc(BlobReader il)
            {
                var length = il.Length;
                if (length == 0) return true;

                branchTargets.Clear();
                if (instructionStartMarks.Length < length)
                    instructionStartMarks = new int[Math.Max(length, Math.Max(256, instructionStartMarks.Length * 2))];
                if (++instructionStartMarkEpoch == int.MaxValue)
                {
                    Array.Clear(instructionStartMarks);
                    instructionStartMarkEpoch = 1;
                }
                var markEpoch = instructionStartMarkEpoch;
                var startMarks = instructionStartMarks;

                // Pass 1: validate instruction boundaries, branch/switch targets, and detect localloc.
                il.Offset = 0;
                while (il.Offset < length)
                {
                    var at = il.Offset;
                    startMarks[at] = markEpoch;
                    ushort value = il.ReadByte();
                    if (value == 0xfe)
                    {
                        if (il.Offset >= length) return false;
                        value = (ushort)(0xfe00 | il.ReadByte());
                    }
                    if (value == 0xfe0f) // localloc -> complex stack-span proof on main thread
                        return false;
                    if (!GameplayCapabilityOpcodes.TryGet(value, out var pass1Opcode))
                        return false;

                    var operandOffset = il.Offset;
                    var step = ReadOperandSize(pass1Opcode.Operand, ref il, length);
                    if (step < 0 || step > length - operandOffset)
                        return false;

                    if (value == 0x45) // switch
                    {
                        il.Offset = operandOffset;
                        var count = il.ReadInt32();
                        var baseOffset = operandOffset + step;
                        for (var i = 0; i < count; i++)
                            branchTargets.Add(baseOffset + il.ReadInt32());
                    }
                    else if (value is >= 0x2B and <= 0x37 || value is >= 0x38 and <= 0x44 || value is 0xDD or 0xDE)
                    {
                        il.Offset = operandOffset;
                        var delta = step == 1 ? il.ReadSByte() : il.ReadInt32();
                        branchTargets.Add(operandOffset + step + delta);
                    }
                    il.Offset = operandOffset + step;
                }

                if (branchTargets.Count != 0)
                {
                    foreach (var target in branchTargets)
                    {
                        if (target < 0 || target >= length || startMarks[target] != markEpoch)
                            return false;
                    }
                }

                // Pass 2: opcode allowlist and token guards.
                var hasInlineTypeModifiers = owner.readonlyByRefModifiers.Count != 0 || owner.unmanagedConstraintMarkers.Count != 0;
                var hasDelegateConstructors = delegateConstructorTokens.Count != 0;
                var hasOwnedDelegates = owner.ownedDelegates.Count != 0;
                var hasMethodGenericStandard = owner.methodGenericStandardMembers.Count != 0;
                var hasStaticSpanInits = owner.staticSpanInitializerTokens.Count != 0;
                var hasStaticByteSpans = owner.staticByteSpanConstructors.Count != 0;
                var hasStackSpans = owner.stackSpanWidths.Count != 0 || owner.relaxedStackSpanConstructors.Count != 0;

                il.Offset = 0;
                while (il.Offset < length)
                {
                    ushort value = il.ReadByte();
                    if (value == 0xfe)
                    {
                        if (il.Offset >= length) return false;
                        value = (ushort)(0xfe00 | il.ReadByte());
                    }
                    if (!GameplayCapabilityOpcodes.TryGet(value, out var opcode))
                        return false;
                    if (value == 0x0029 /* calli */ || value == 0x0027 /* jmp */ ||
                        value == 0x00D0 /* ldtoken */ && !owner.allowReflectionTypeTokens || value == 0x00C6 /* mkrefany */ ||
                        value == 0xFE1D /* refanytype */ || value == 0x00C2 /* refanyval */ ||
                        value is 0xFE0F or 0xFE17 or 0xFE18)
                        return false;

                    var operandOffset = il.Offset;
                    var size = ReadOperandSize(opcode.Operand, ref il, length);
                    if (size < 0 || size > length - operandOffset)
                        return false;

                    if (size == 4)
                    {
                        if (opcode.Operand == OperandType.InlineType)
                        {
                            if (hasInlineTypeModifiers)
                            {
                                il.Offset = operandOffset;
                                var type = MetadataTokens.EntityHandle(il.ReadInt32());
                                if (type.Kind == HandleKind.TypeReference &&
                                    (owner.readonlyByRefModifiers.ContainsKey((TypeReferenceHandle)type) ||
                                     owner.unmanagedConstraintMarkers.Contains((TypeReferenceHandle)type)))
                                    return false;
                            }
                        }
                        else if (opcode.Operand is OperandType.InlineMethod or OperandType.InlineTok)
                        {
                            il.Offset = operandOffset;
                            var memberToken = il.ReadInt32();
                            if (hasMethodGenericStandard && owner.methodGenericStandardMembers.ContainsKey(memberToken))
                                return false;
                            if (hasStaticSpanInits && owner.staticSpanInitializerTokens.Contains(memberToken))
                                return false;
                            if ((hasStaticByteSpans && owner.staticByteSpanConstructors.ContainsKey(memberToken)) ||
                                (hasStackSpans && (owner.stackSpanWidths.ContainsKey(memberToken) || owner.relaxedStackSpanConstructors.Contains(memberToken))))
                                return false;

                            if (value == 0x00D0 /* ldtoken */)
                            {
                                var handle = MetadataTokens.EntityHandle(memberToken);
                                if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                                {
                                    _ = ResolveEntityType(handle);
                                    if (deferCurrent) return false;
                                }
                                else
                                {
                                    // Static array/span FieldDefinition initializer or invalid token -> main thread.
                                    return false;
                                }
                            }

                            if (hasDelegateConstructors)
                            {
                                if (hasOwnedDelegates && (memberToken & unchecked((int)0xff000000)) == 0x06000000)
                                {
                                    var mdHandle = (MethodDefinitionHandle)MetadataTokens.EntityHandle(memberToken);
                                    if (owner.ownedDelegates.ContainsKey(md.GetMethodDefinition(mdHandle).GetDeclaringType()))
                                        return false;
                                }
                                if (delegateConstructorTokens.Contains(memberToken))
                                    return false;
                            }
                        }
                    }

                    il.Offset = operandOffset + size;
                }

                return true;
            }

            private static int ReadOperandSize(OperandType operand, ref BlobReader il, int length) => operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => ReadSwitchSize(ref il, length),
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod or
                    OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                _ => -1
            };

            private static int ReadSwitchSize(ref BlobReader il, int length)
            {
                var start = il.Offset;
                if (length - start < 4) return -1;
                var count = il.ReadInt32();
                if (count < 0 || count > (length - start - 4) / 4) return -1;
                return checked(4 + count * 4);
            }

            private Shape ResolveEntityType(EntityHandle handle) => handle.Kind switch
            {
                HandleKind.TypeReference => GetTypeFromReference(md, (TypeReferenceHandle)handle, 0),
                HandleKind.TypeDefinition => GetTypeFromDefinition(md, (TypeDefinitionHandle)handle, 0),
                HandleKind.TypeSpecification => GetTypeFromSpecification(md, null, (TypeSpecificationHandle)handle, 0),
                _ => Defer()
            };

            private Shape Defer()
            {
                deferCurrent = true;
                return DeferredShape;
            }

            public Shape GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            {
                if (deferCurrent) return DeferredShape;
                if (rawTypeKind == 0 && owner.readonlyByRefModifiers.ContainsKey(handle))
                    return Defer();
                if (owner.provenBinderSignatureTypes.Contains(handle))
                    return Defer();
                var row = MetadataTokens.GetRowNumber(handle);
                if ((uint)row < (uint)owner.resolvedTypeReferences.Length && owner.resolvedTypeReferences[row] is { } cached)
                {
                    if (depth + cached.NestingDepth > 64) return Defer();
                    return cached.Shape;
                }
                return Defer();
            }

            public Shape GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            {
                if (deferCurrent) return DeferredShape;
                var row = MetadataTokens.GetRowNumber(handle);
                if ((uint)row < (uint)owner.resolvedTypeDefinitions.Length && owner.resolvedTypeDefinitions[row] is { } cached)
                    return cached;
                if ((uint)row < (uint)owner.definitionTypeNames.Length && owner.definitionTypeNames[row] is { } name)
                {
                    if (owner.definitionTypeDepths[row] > 64) return Defer();
                    if (!newlyReferencedTypeDefs.ContainsKey(row))
                        newlyReferencedTypeDefs[row] = currentMethodRow;
                    return new Shape(name, owner.ownIdentity, true);
                }
                return Defer();
            }

            public Shape GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            {
                if (deferCurrent) return DeferredShape;
                if (++depth > 64)
                {
                    depth--;
                    return Defer();
                }
                var outermost = activeSpecificationBytes == 0;
                try
                {
                    var type = reader.GetTypeSpecification(handle);
                    BoundedSignature.Check(reader, type.Signature, kind: null, budget: currentBudget);
                    activeSpecificationBytes += reader.GetBlobReader(type.Signature).Length;
                    if (activeSpecificationBytes > BoundedSignature.MaxNestedTypeSpecificationBytes)
                        return Defer();
                    return type.DecodeSignature(this, genericContext);
                }
                finally
                {
                    if (outermost) activeSpecificationBytes = 0;
                    depth--;
                }
            }

            public Shape GetPrimitiveType(PrimitiveTypeCode code)
            {
                if (deferCurrent) return DeferredShape;
                if (code is PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr or PrimitiveTypeCode.TypedReference)
                    return Defer();
                var idx = (int)code;
                if ((uint)idx < (uint)PrimitiveShapes.Length && PrimitiveShapes[idx] is { } cached)
                    return cached;
                return new(code.ToString(), "primitive", false, "System." + code);
            }

            public Shape GetArrayType(Shape elementType, ArrayShape shape) =>
                deferCurrent || shape.Rank is < 1 or > 32
                    ? Defer()
                    : elementType with { EncodedName = elementType.SignatureName + "[" + new string(',', shape.Rank - 1) + "]", IsByRef = false };

            public Shape GetSZArrayType(Shape elementType) =>
                deferCurrent ? DeferredShape : elementType with { EncodedName = elementType.SignatureName + "[]", IsByRef = false };

            public Shape GetByReferenceType(Shape elementType) =>
                deferCurrent ? DeferredShape : elementType with { EncodedName = elementType.SignatureName + "&", IsByRef = true };

            public Shape GetPointerType(Shape elementType) => Defer();
            public Shape GetFunctionPointerType(MethodSignature<Shape> signature) => Defer();

            public Shape GetGenericInstantiation(Shape genericType, ImmutableArray<Shape> typeArguments) =>
                deferCurrent
                    ? DeferredShape
                    : genericType with { EncodedName = genericType.SignatureName + "<" + string.Join(",", typeArguments.Select(type => type.SignatureName)) + ">" };

            public Shape GetGenericMethodParameter(object? genericContext, int index) => new("!!" + index, owner.ownIdentity, true);
            public Shape GetGenericTypeParameter(object? genericContext, int index) => new("!" + index, owner.ownIdentity, true);

            public Shape GetModifiedType(Shape modifier, Shape unmodifiedType, bool isRequired)
            {
                if (deferCurrent || !modifier.InModifier.IsNil) return Defer();
                return unmodifiedType;
            }

            public Shape GetPinnedType(Shape elementType) => Defer();
        }
    }
}
