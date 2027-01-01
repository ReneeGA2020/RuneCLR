# Actionable diagnostics

> **Historical log notice (2027-01):** The incremental notes below are from October 2026 (issues #5, #8, and #16 referenced inline have since been closed; #15 remains open to refresh this document and evaluate optional Portable PDB source-line mapping). See [Roadmap](roadmap.md) for current issue status.

Draft of desktop diagnostics already thrown. It is not an iOS result.

These checks throw InvalidDataException. Callers distinguish them by message prefix, not by exception type.

| Condition | Message prefix |
| --- | --- |
| Restricted UGC capability denial | Capability profile 'managed-il-gameplay-v1': |
| Dependency metadata identity mismatch | Dependency metadata identity mismatch: |
| Unsupported managed-IL shape, such as P/Invoke or a native entry point | The inspector reason itself, without the capability-profile prefix |

A capability denial is not an identity mismatch, and neither prefix means the package ran. Source-location and symbol mappings are not described here. Full .NET and arbitrary NuGet compatibility are not accepted. Physical iOS was not run.

Package InvalidDataException messages still do not include a source file line. GameplayCapabilityPolicy.cs now includes the IL byte offset for an unsupported, unknown, or truncated opcode and for a truncated operand or switch, for example "IL opcode 'calli' is unsupported at IL offset 0." ManagedAssemblyInspector.cs includes the method name and metadata token, as in "Method '...' token 0x........ uses P/Invoke or InternalCall, unsupported in managed-il-v1.", but not a source line or an IL offset. Symbol mappings remain a #15 gap.

Source compilation is separate. SourceCompiler.ConvertDiagnostic copies Roslyn's diagnostic id, invariant message, severity, and, when the location is in source, the file plus a 1-based line and column into CompilationDiagnostic. It uses GetLineSpan and does not honor an author #line remap. That source path does not add an IL offset to the package inspector exceptions above.

Source compilation emits no PDB, so the package inspector cannot map an IL offset back to a source line. SourceCompiler calls compilation.Emit on the assembly stream only; the call site notes that there is no PDB, disk output, analyzers, or generators. The packaging case "Compiler output is deterministic and contains no PDB" (DeterministicOutput) asserts that the PE debug directory contains neither CodeView nor EmbeddedPortablePdb. Source locations exist only on CompilationDiagnostic. DiagnosticLocations asserts that an author remap #line 700 "invented.cs" is ignored and CS0246 is reported at authors/problem.cs line 4, column 5. ScriptDirectives asserts that #r and #load errors are reported at directives.cs line 1. ConvertDiagnostic uses GetLineSpan and does not honor an author line remap. The inspector does not read a PDB or sequence points. InvalidDataException text still has no source file line. Method rejections include a metadata token, and opcode rejections include an IL offset. This note does not add symbol mapping. Issue 15 stays open. Physical iOS was not run.

The product compiler defaults allowUnsafe to false. Author pointer source is therefore rejected with CS0227 before packaging. A packaging-only compile can pass allowUnsafe true. Both an int pointer method and a function-pointer parameter then compile, and GameplayCapabilityPolicy rejects each assembly because System.Security.Permissions.SecurityAction is not approved. Those two fixtures do not reach the separate sentences "Pointer signatures are unsupported." and "Function-pointer signatures are unsupported." Packaging tests passed 87/87. This does not admit unsafe IL. Issue 5 stays open.

A packaging fixture compiles an ordinary ref int method, then changes those byref markers to pointer markers without loading the image. GameplayCapabilityPolicy reports Pointer signatures are unsupported. Packaging tests passed 88/88. The unsafe-compile fixtures still stop because SecurityAction is not approved and do not reach that sentence. Issue 5 stays open.

An author ref struct compiles with the product compiler. The capability profile rejects that assembly because System.Runtime.CompilerServices.IsByRefLikeAttribute is not approved. This fixture does not reach the separate sentence Author byref-like types are unsupported. Packaging tests passed 89/89. Issue 5 stays open.

An author instance constructor that stores 41 runs before OnStart. The session logs value=41, completes one tick, and the map context is collected. Packaging tests passed 90/90. Issue 5 stays open.

An author static constructor that stores 41 also runs before OnStart. The session logs value=41, completes one tick, and the map context is collected. Packaging tests passed 91/91. Issue 5 stays open.

A throwing author constructor fails the session before OnStart. The host-owned error names AuthorCtorException, no log line is written, no entity is created, and the map context is collected. The next package still runs. Packaging tests passed 92/92. Issue 5 stays open.

A throwing author static constructor fails the session before OnStart. The host-owned error is still a TypeInitializationException, and that exception's own message does not include the author exception name. DescribeFailure now appends the inner exception type name, so the error text contains AuthorStaticCtorException. No log line is written, no entity is created, and the map context is collected. After the weak reference is dead the assembly file can still be locked; another GC.Collect and WaitForPendingFinalizers lets the file be deleted, and that lock is not held for the life of the process. The next package still runs. Packaging tests passed 93/93. Issue 5 stays open.

Generic, nested, abstract, internal, and inherited entry shapes are rejected before a map run. A generic entry is reported as "Entry type 'GameScript' was not found; nested entries are unsupported." Nested, abstract, and internal entries are reported as "Entry 'GameScript' must be a public, nonabstract, nongeneric, nonnested class." An inherited entry is reported as "Entry 'GameScript' must directly extend System.Object; inherited entry implementations are unsupported." The next legal package still runs. Packaging tests passed 94/94. Issue 5 stays open.

A parameterized constructor and overloaded, explicit, or generic callbacks are rejected before a map run. A constructor other than one public parameterless instance constructor is reported as "Entry 'GameScript' needs exactly one public instance parameterless constructor." An extra OnStart is reported as "Entry callback 'OnStart' must be one public nongeneric instance method; explicit/inherited/overloaded callbacks are unsupported." An explicit OnTick is reported as "Entry callback 'OnTick' must be one public nongeneric instance method; explicit/inherited/overloaded callbacks are unsupported." A generic OnStop is reported as "Entry callback 'OnStop' must be one public nongeneric instance method; explicit/inherited/overloaded callbacks are unsupported." The next legal package still runs. Packaging tests passed 95/95. Issue 5 stays open.

An instance field initializer private readonly int value = Fail() fails before OnStart. The host-owned error is "AuthorFieldException: Exception of type 'AuthorFieldException' was thrown." with no completed ticks and no logs. A static field initializer that nothing reads does not run before OnStart; that session completes one tick and logs started. Reading the static field from private readonly int copy = value triggers it before OnStart. That error is "System.TypeInitializationException: The type initializer for 'GameScript' threw an exception. (AuthorStaticFieldException)", with no logs and no entities, and the map context is collected. The next package still runs. Packaging tests passed 96/96. Issue 5 stays open.

A throwing OnStart keeps the log written before the exception. OnStop still writes stopped, the spawned entity is released, the map context is collected, and the next package still runs. An entry that does not implement IMapScript is rejected before run, reported as "Entry 'GameScript' must directly implement RuneCLR.IMapScript from '". Packaging tests passed 98/98. Issue 5 stays open.

A throwing OnTick on the second tick keeps the earlier started and tick=0 logs. OnStop still writes stopped, and the failed tick is not counted in CompletedTicks. When OnStop itself throws, the error starts with OnStop: and contains the author exception name, the startup log remains, and the entity is released. The next package still runs. Packaging tests passed 100/100. Issue 5 stays open.

A custom delegate compiles, then capability validation rejects it because System.MulticastDelegate is not approved. The error contains "Capability profile 'managed-il-gameplay-v1':" and "Type 'System.MulticastDelegate' is not approved." An async void OnStart also compiles, then the same check rejects it because System.Type is not approved. The error contains "Type 'System.Type' is not approved." There is no separate async sentence. The next legal package still runs. Packaging tests passed 101/101. Issue 5 stays open.

The first when filter returns false and the second returns true. The host log is misses=1;hits=1, the session completes one tick, the map context is collected, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not an iOS result. Packaging tests passed 102/102. Issue 5 stays open.

With OperationBudgetPerCallback = 1, one Log after 1000 pure additions completes and the log is sum=499500. A second Log in the same callback fails with The cooperative operation budget was exceeded. This records a host API quota. It does not stop a pure computation loop, and it is not the coarse deadline in Issue 16. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 103/103. Issue 5 stays open. Issue 16 stays open.

Repeat, RegisterResource, Subscribe, and RequestWork pass the C# compiler. The capability profile rejects them before run. The errors contain "Capability profile 'managed-il-gameplay-v1':" and "Member 'RuneCLR.IMapContext.Repeat' is not approved.", "Member 'RuneCLR.IMapContext.RegisterResource' is not approved.", "Member 'RuneCLR.IMapContext.Subscribe' is not approved.", and "Member 'RuneCLR.IMapContext.RequestWork' is not approved." Those calls do not execute. This is a static rejection on stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 104/104. Issue 5 stays open. Issue 8 stays open.

Schedule, TryTakeScheduled, PendingScheduled, ReleaseResource, PendingResources, TryTakeWork, PendingWork, RaiseSignal, TryTakePosted, and PendingPosted pass the C# compiler. The capability profile rejects them before run with sentences of the form "Member 'RuneCLR.IMapContext.Schedule' is not approved." Those calls do not execute. This is a static rejection on stock desktop JIT, not interpreter evidence and not iOS. Signal events were not tested. Packaging tests passed 105/105. Issue 5 stays open. Issue 8 stays open.

A Signal subscription passes the C# compiler. The capability profile rejects it before run because System.Action`1 is not approved. The error contains "Capability profile 'managed-il-gameplay-v1':" and "Type 'System.Action`1' is not approved." The subscription does not execute, and the rejection does not reach add_Signal. This is a static rejection on stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 106/106. Issue 5 stays open. Issue 8 stays open.

get_MapId is approved by the capability profile. OnStart reads MapId and the log is CapabilityGame. The session completes one tick, the map context is collected, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 107/107. Issue 5 stays open.

An author call to Charge(1) followed by one Log completes when OperationBudgetPerCallback is 2, and the log is charged. Charge(2) with a budget of 1 fails during OnStart. The error is The cooperative operation budget was exceeded. This is a host API quota, not the coarse deadline in Issue 16. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 108/108. Issue 5 stays open. Issue 16 stays open.

An author calls SpawnEntity and then DestroyEntity. The log is released, one entity is created and one is released, and none remain. The session completes one tick, the map context is collected, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 109/109. Issue 5 stays open.

DestroyEntity(default) fails during OnStart. The host-owned error contains The entity does not belong to this session. No log is written, no entity is created, the map context is collected, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 110/110. Issue 5 stays open.

A blank entity name and a 129-character entity name both fail during OnStart. The blank name error contains cannot be an empty string or composed entirely of whitespace. The overlong name error contains Entity names cannot exceed 128 characters. No log is written, no entity is created, the map context is collected, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 111/111. Issue 5 stays open.

A null log and a 2049-character log both fail during OnStart. The null log error contains Value cannot be null. The overlong log error contains The session log limit was exceeded. No log is kept, no entity is created, the map context is collected, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 112/112. Issue 5 stays open.

The first log is kept and the second fails with The session log limit was exceeded. The first entity is created and the second fails with The entity limit was exceeded. That entity is released when the session stops. The next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 113/113. Issue 5 stays open.

After the author catches the second log at the host limit, the session still fails. The first log one remains, no tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 114/114. Issue 5 stays open.

After the author catches the second entity at the host limit, the session still fails. One entity is created and released when the session stops. No log is written, no tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 115/115. Issue 5 stays open.

After the author catches the entity limit, OnStop is still called, but its Log is not stored because the latched limit is raised again. The error contains both The entity limit was exceeded. and OnStop:. The entity is released, no tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 116/116. Issue 5 stays open. Issue 8 stays open.

An OnStop that calls no host API does not add OnStop: to the error. The error is only The entity limit was exceeded. The entity is still released. No log is written, no tick is completed, and the next package still runs. By contrast, a Log inside OnStop raises the same latched limit again. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 117/117. Issue 5 stays open. Issue 8 stays open.

After a latched log limit, a Log inside OnStop does not store stopped, and the error also contains OnStop:. An empty OnStop does not add OnStop:. The first log one remains in both cases. No tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 118/118. Issue 5 stays open. Issue 8 stays open.

After a latched entity limit, SpawnEntity inside OnStop does not create another entity, and the error also contains OnStop:. The original entity is still released. No log is written, no tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 119/119. Issue 5 stays open. Issue 8 stays open.

After a latched log limit, SpawnEntity inside OnStop does not create an entity, and the error still names the log limit and also contains OnStop:. The first log one remains. No tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 120/120. Issue 5 stays open. Issue 8 stays open.

After a latched log limit, reading MapId inside OnStop does not throw and does not add OnStop:. The id remains CapabilityGame, so no further log is written. The first log one remains. The session still fails with the log limit, no tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 121/121. Issue 5 stays open. Issue 8 stays open.

After a caught log limit in OnStart, OnTick does not run, so a log of ticked is absent. An empty OnStop does not add OnStop:. The error is only The session log limit was exceeded. The first log one remains, no tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 122/122. Issue 5 stays open. Issue 8 stays open.

After a caught log limit on the first tick, the failed tick is not counted and a later tick does not run, so a log of later is absent. An empty OnStop does not add OnStop:. The error is only The session log limit was exceeded. The first log one remains, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 123/123. Issue 5 stays open. Issue 8 stays open.

After OnTick catches the log limit and then throws AuthorTickException, an empty OnStop does not add OnStop:. The latched limit is appended after the author failure. The error contains AuthorTickException: author-tick and then RuneCLR.Runtime.MapLimitException: The session log limit was exceeded. The first log one remains, no tick is completed, and the next package still runs. This is stock desktop JIT, not interpreter evidence and not iOS. Packaging tests passed 124/124. Issue 5 stays open. Issue 8 stays open.

A non-positive Charge fails in OnStart before OnTick. Charge(0) and Charge(-1) both fail with System.ArgumentOutOfRangeException. The shared text is operations ('0') must be a non-negative and non-zero value. (Parameter 'operations'), or the same sentence for -1. The second line, Actual value was 0. or Actual value was -1., is present on Windows, Ubuntu, and macOS. Windows separates it with CRLF. Ubuntu and macOS separate it with LF. Logs do not contain after or ticked, no tick is completed, entity counts stay 0, and an empty OnStop does not add OnStop:. The next package still runs. Packaging tests passed 125/125. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

Charge(int.MaxValue) fails in OnStart with the cooperative operation budget, not ArgumentOutOfRangeException. OnTick does not run, an empty OnStop does not add OnStop:, and the next package still runs. Packaging tests passed 126/126. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

With OperationBudgetPerCallback set to 1, Charge(1) succeeds in OnStart, again in OnTick, and again in OnStop. The session completes 1 tick, writes no log, and does not report a budget failure. The next package still runs. Packaging tests passed 127/127. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

After OnStart spends its one operation, OnTick receives a fresh budget and Charge(2) still fails that tick. The failed tick is not counted. An empty OnStop does not add OnStop:. The error is only the cooperative operation budget. The next package still runs. Packaging tests passed 128/128. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

With TickCount 2 and TickDuration 50 milliseconds, OnTick observes indexes 0 and 1 and Delta.Ticks 500000 for both. The session completes both ticks, and the next package still runs. Packaging tests passed 129/129. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

With TickCount 0, OnStart and OnStop still run, and OnTick does not. The logs are start and stop. No tick is completed, and the next package still runs. Packaging tests passed 130/130. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

A negative TickCount is rejected before the author runs. MapRunner.Run throws System.ArgumentOutOfRangeException with ParamName TickCount. The shared Message is TickCount ('-1') must be a non-negative value. (Parameter 'TickCount'). The second line, Actual value was -1., is present on Windows, Ubuntu, and macOS. Windows separates it with CRLF. Ubuntu and macOS separate it with LF. The next package still runs. Packaging tests passed 131/131. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

A zero TickDuration is rejected before the author runs. MapRunner.Run throws System.ArgumentOutOfRangeException with ParamName TickDuration. The shared Message is TickDuration ('00:00:00') must be greater than '00:00:00'. (Parameter 'TickDuration'). The second line, Actual value was 00:00:00., is present on Windows, Ubuntu, and macOS. Windows separates it with CRLF. Ubuntu and macOS separate it with LF. The next package still runs. Packaging tests passed 132/132. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

A negative TickDuration is rejected before the author runs. MapRunner.Run throws System.ArgumentOutOfRangeException with ParamName TickDuration. The shared Message is TickDuration ('-00:00:00.0000001') must be greater than '00:00:00'. (Parameter 'TickDuration'). The second line, Actual value was -00:00:00.0000001., is present on Windows, Ubuntu, and macOS. Windows separates it with CRLF. Ubuntu and macOS separate it with LF. The next package still runs. Packaging tests passed 133/133. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

The default MapRunOptions run three ticks of 50 milliseconds. OnTick logs 0:500000, 1:500000, and 2:500000. The session completes, and the next package still runs. Packaging tests passed 134/134. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

An entity spawned in OnStart is destroyed on the first tick. The next tick logs tick1 and then DestroyEntity fails because the entity is gone. That tick is not counted. An empty OnStop does not add OnStop:. The first entity is released, and the next package still runs. Packaging tests passed 135/135. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

An entity spawned in OnStart and left alive is released when the session completes. The logs are made and tick. One tick completes, no error is reported, and the next package still runs. Packaging tests passed 136/136. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

The author catches a second DestroyEntity of the same id. The session still completes. The other entity is then destroyed. The logs are made, tick, gone, and kept. One tick completes, and the next package still runs. Packaging tests passed 137/137. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

Destroying one entity leaves the other alive until session completion. The logs are made and tick. One tick completes, both entities are released, and the next package still runs. Packaging tests passed 138/138. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

OnStop can destroy an entity spawned in OnStart. The logs are made, tick, and stopped. One tick completes, the entity is released, and the next package still runs. Packaging tests passed 139/139. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

Destroying an already removed entity in OnStop fails and adds OnStop:. The completed tick remains. The logs are made and tick, not stopped. The entity stays released, and the next package still runs. Packaging tests passed 140/140. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

An empty log string is stored. It is not treated as a null log. The session completes one tick, and the next package still runs. Packaging tests passed 141/141. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

A log of one space is stored unchanged. It is not rejected as whitespace. The session completes one tick, and the next package still runs. Packaging tests passed 142/142. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

An entity name of one space is rejected. No entity is created, no tick completes, and the next package still runs. Packaging tests passed 143/143. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.

A log of exactly 2048 characters is stored. The session completes one tick, and the next package still runs. Packaging tests passed 144/144. This is stock desktop JIT, not interpreter evidence and not iOS. Issue 5 stays open. Issue 8 stays open.
