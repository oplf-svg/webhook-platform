namespace Platform.Core;

/// <summary>What an event says, once it has been read: an order, a run of a workflow, or GitHub's ping.</summary>
#pragma warning disable CA1040 // It only says which records belong together; the ledger decides what each of them does.
public interface IEvent;
#pragma warning restore CA1040

/// <summary>What GitHub sends once, when a hook is made. It changes nothing.</summary>
public sealed record Ping : IEvent;
