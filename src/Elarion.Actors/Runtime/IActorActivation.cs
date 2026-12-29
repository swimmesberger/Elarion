namespace Elarion.Actors.Runtime;

/// <summary>The cell-side seam a running turn talks to: activation retention for live streams.</summary>
internal interface IActorActivation {
    /// <summary>
    /// Increments the retention count; disposing the result releases it (idempotent). Behind
    /// <c>ActorWorkItem.RetainActivation</c> (ADR-0052 refCount lifetime): a live stream enumeration
    /// retains its activation so <b>idle</b> passivation never ends a stream mid-flight. Shutdown is deliberately
    /// unaffected and still drains, which is why the streaming actor keeps the complete-the-hub-on-deactivate obligation.
    /// </summary>
    IDisposable Retain();
}
