namespace RuneCLR.Runtime;

public enum MapExecutionPolicy
{
    Default,
    RequireInterpreter
}

public sealed record MapRunOptions
{
    public MapExecutionPolicy ExecutionPolicy { get; init; } = MapExecutionPolicy.Default;
    // Opt-in until every loading/entry path has matching runtime enforcement.
    public RuneCLR.Packages.IApiAccessPolicy? PrototypeApiPolicy { get; init; }
    public IReadOnlyList<System.Reflection.Assembly> PrototypeSharedAssemblies { get; init; } = [];
    // Opt-in requirement that the runtime enforce policy from actual stack origin.
    public bool PrototypeRequireOriginScan { get; init; }
    // Experimental native IR-dispatch budget, not a complete execution-time sandbox.
    public long? PrototypeInstructionBudget { get; init; }
    public TimeSpan? PrototypeCallbackDeadline { get; init; }
    // Sampling source for the callback deadline. Clock (the default) is the original v1 clock ABI.
    // Epoch needs the runtime epoch capability, a process-wide trusted ticker and a process-latched
    // period; a runtime without the capability fails before any author file, never downgrades.
    public MapDeadlineMode PrototypeDeadlineMode { get; init; } = MapDeadlineMode.Clock;
    public int PrototypeDeadlineEpochPeriodMicros { get; init; } = 10_000;
    public int PrototypeDeadlinePollInterval { get; init; } = 100;
    public long PrototypeCleanupInstructionBudget { get; init; } = 4_096;
    // Only MapRunner.Run uses TickCount; pumped sessions advance when the host calls Tick.
    public int TickCount { get; init; } = 3;
    public TimeSpan TickDuration { get; init; } = TimeSpan.FromMilliseconds(50);
    public int OperationBudgetPerCallback { get; init; } = 1_000;
    public int MaxEntities { get; init; } = 128;
    public int MaxLogMessages { get; init; } = 128;
    public int MaxScheduledSignals { get; init; } = 128;
    public int MaxWorkItems { get; init; } = 128;
    public int MaxResources { get; init; } = 128;

    internal void Validate()
    {
        if (!Enum.IsDefined(ExecutionPolicy)) throw new ArgumentOutOfRangeException(nameof(ExecutionPolicy));
        if (PrototypeApiPolicy is not null && ExecutionPolicy != MapExecutionPolicy.RequireInterpreter)
            throw new ArgumentException("A UGC API policy requires RequireInterpreter.", nameof(ExecutionPolicy));
        ArgumentNullException.ThrowIfNull(PrototypeSharedAssemblies);
        if (PrototypeSharedAssemblies.Count != 0 && PrototypeApiPolicy is null)
            throw new ArgumentException("Explicit shared assemblies require a UGC API policy.");
        if (PrototypeRequireOriginScan &&
            (PrototypeApiPolicy is null || ExecutionPolicy != MapExecutionPolicy.RequireInterpreter))
            throw new ArgumentException("Prototype origin scanning requires RequireInterpreter and a UGC API policy.");
        if (PrototypeInstructionBudget is { } instructionBudget)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(instructionBudget, nameof(PrototypeInstructionBudget));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(PrototypeCleanupInstructionBudget);
        if (PrototypeInstructionBudget is not null && ExecutionPolicy != MapExecutionPolicy.RequireInterpreter)
            throw new ArgumentException("Prototype instruction budgets require RequireInterpreter.", nameof(ExecutionPolicy));
        if (PrototypeCallbackDeadline is { } deadline)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
            if (ExecutionPolicy != MapExecutionPolicy.RequireInterpreter || PrototypeInstructionBudget is not null)
                throw new ArgumentException("Callback deadlines require RequireInterpreter and a separate instruction-budget lane.");
            // Clock keeps the original 1/100/1000 set. Epoch additionally accepts a 10,000
            // admission poll interval for performance experiments; forced boundary polls are
            // unchanged, the default stays 100 and the native capability is still required
            // before any author code is opened.
            bool pollIntervalAllowed = PrototypeDeadlinePollInterval is 1 or 100 or 1000 ||
                (PrototypeDeadlineMode == MapDeadlineMode.Epoch && PrototypeDeadlinePollInterval == 10_000);
            if (!pollIntervalAllowed)
                throw new ArgumentOutOfRangeException(nameof(PrototypeDeadlinePollInterval));
        }
        if (!Enum.IsDefined(PrototypeDeadlineMode))
            throw new ArgumentOutOfRangeException(nameof(PrototypeDeadlineMode));
        if (PrototypeDeadlineMode == MapDeadlineMode.Epoch)
        {
            if (PrototypeCallbackDeadline is null)
                throw new ArgumentException("Epoch deadline mode requires PrototypeCallbackDeadline.", nameof(PrototypeDeadlineMode));
            if (PrototypeDeadlineEpochPeriodMicros is < 1 or > 1_000_000)
                throw new ArgumentOutOfRangeException(nameof(PrototypeDeadlineEpochPeriodMicros));
        }
        ArgumentOutOfRangeException.ThrowIfNegative(TickCount);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(TickDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(OperationBudgetPerCallback);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxEntities);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxLogMessages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxScheduledSignals);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxWorkItems);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxResources);
    }
}

/// <summary>Sampling source for the prototype callback deadline.</summary>
public enum MapDeadlineMode
{
    /// <summary>Original v1 clock mode; the default and the only mode old runtimes support.</summary>
    Clock,
    /// <summary>Opt-in shared-ticker epoch mode; requires the additive runtime capability.</summary>
    Epoch
}

public enum MapRunOutcome
{
    Completed,
    Failed
}

public sealed record MapRunReport(
    string MapId,
    MapRunOutcome Outcome,
    int CompletedTicks,
    int CreatedEntities,
    int ReleasedEntities,
    int RemainingEntities,
    IReadOnlyList<string> Logs,
    string? Error)
{
    public MapExecutionPolicy ExecutionPolicy { get; init; }
    public int ExecutionPolicyVersion { get; init; }
    public PrototypeBudgetSnapshot? PrototypeBudget { get; init; }
    public CallbackDeadlineSnapshot? PrototypeDeadline { get; init; }
}

public sealed record CallbackDeadlineSnapshot(long ClockFrequency, long ClockChecks, long AdmittedOperations,
    bool Active, int PollInterval, long LastToken, int Reason)
{
    // Epoch evidence. Clock snapshots leave these at zero and never query the additive fields,
    // so an old v1 runtime without fields 8..10 keeps working unchanged.
    public int Mode { get; init; }
    public long EpochBudgetTicks { get; init; }
    public long CurrentGlobalEpoch { get; init; }
}

// Scalars copied before Unload; no session context, author metadata or exception is retained.
public sealed record PrototypeBudgetSnapshot(
    long ExecutionRemaining,
    long ExecutionExecuted,
    bool ExecutionExhausted,
    bool IsTerminated,
    int Reason,
    int Phase,
    long CleanupRemaining,
    long CleanupExecuted);

public sealed record MapRunResult(MapRunReport Report, UnloadTicket Unload);

public readonly record struct MapEntityInfo(EntityId Id, string Name);

public readonly record struct MapWorkInfo(long Id, string Name);

public readonly record struct MapResourceInfo(string Name);

public sealed class UnloadTicket
{
    private readonly WeakReference _context;

    internal UnloadTicket(WeakReference context) => _context = context;

    // Observe after Run/Stop or a failed Tick returns; callback stacks can keep the context alive.
    public bool IsCollected => !_context.IsAlive;
}
