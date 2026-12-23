using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private bool ProveInlineFriendIsolation(string helperType)
        {
            bool grantsFriendAccess = metadata.GetAssemblyDefinition().GetCustomAttributes().Any(handle =>
            {
                var constructor = metadata.GetCustomAttribute(handle).Constructor;
                if (constructor.Kind != HandleKind.MemberReference) return false;
                var member = metadata.GetMemberReference((MemberReferenceHandle)constructor);
                return IsRuntimeType(member.Parent, typeof(InternalsVisibleToAttribute));
            });
            if (!grantsFriendAccess) return true;
            // These bytes are host-supplied definition evidence for the complete
            // selected author closure, not a grant to load another friend later.
            // Each actual author image must still pass normal admission.
            if (!RequiredAuthorReflection.HasActiveAdmissionGuard(apiPolicy) ||
                privateConsumerImages is null || privateDelegateDefinitions is null ||
                !privateConsumerImages.ContainsKey(ownIdentity) ||
                privateIdentities.Any(identity => !privateConsumerImages.ContainsKey(identity))) return false;
            int bytesRemaining = 4 * ManagedAssemblyInspector.MaximumImageBytes;
            foreach (var (identity, bytes) in privateConsumerImages)
            {
                if (bytes.Length > bytesRemaining || !privateDelegateDefinitions.TryGetValue(identity, out var evidence)) return false;
                bytesRemaining -= bytes.Length;
                signatureWork.Charge(bytes.Length);
                var snapshot = bytes.ToArray();
                if (!Convert.ToHexString(SHA256.HashData(snapshot)).Equals(evidence.ImageSha256, StringComparison.OrdinalIgnoreCase)) return false;
                if (StringComparer.OrdinalIgnoreCase.Equals(identity, ownIdentity))
                {
                    if (!snapshot.AsSpan().SequenceEqual(pe.GetEntireImage().GetContent().AsSpan())) return false;
                    continue;
                }
                using var image = new PEReader(new MemoryStream(snapshot, writable: false));
                var reader = image.GetMetadataReader(MetadataReaderOptions.None);
                if (!reader.IsAssembly || reader.AssemblyFiles.Count != 0 || reader.ExportedTypes.Count != 0 ||
                    !StringComparer.OrdinalIgnoreCase.Equals(Identity(reader), identity)) return false;
                var decoder = new Decoder(reader, identity, signatureWork);
                foreach (var handle in reader.TypeReferences)
                {
                    signatureWork.Charge(0);
                    var reference = decoder.Type(handle);
                    if (reference.Name == helperType && StringComparer.OrdinalIgnoreCase.Equals(reference.Assembly, ownIdentity))
                        return false;
                }
            }
            return true;
        }
    }
}
