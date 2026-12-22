namespace Elarion.Generators;

/// <summary>
/// Where the authorization stage of a handler's or a stream handler's pipeline stands (ADR-0246), decided in one place
/// for both registration generators: the way in checks who may call, and the pipeline the application resolves evaluates
/// the resource rules only, so it has the stage only when there is one.
/// </summary>
internal enum AuthorizationStagePlacement {
    /// <summary>No stage: no requirement, or a handler without a way in and without a resource rule.</summary>
    None,

    /// <summary>The stage stands in the way in only, behind <c>if (wayIn)</c>, and checks who may call (its default).</summary>
    WayInOnly,

    /// <summary>The stage stands in both registrations, for the resource rules, and is told which one it is in.</summary>
    Both
}

/// <summary>The decision of <see cref="AuthorizationStagePlacement"/> and the argument it gives the stage.</summary>
internal static class AuthorizationStages {
    /// <summary>Where the stage stands for a handler with these facts.</summary>
    public static AuthorizationStagePlacement Place(bool hasAuthorization, bool hasWayIn, bool hasResourceRules) {
        if (!hasAuthorization) return AuthorizationStagePlacement.None;
        if (hasResourceRules) return AuthorizationStagePlacement.Both;
        return hasWayIn ? AuthorizationStagePlacement.WayInOnly : AuthorizationStagePlacement.None;
    }

    /// <summary>
    /// The value of the stage's <c>checksCaller:</c> argument, or <see langword="null"/> when the stage takes none (it
    /// stands in the way in only, where checking who may call is the default).
    /// </summary>
    public static string? ChecksCaller(AuthorizationStagePlacement placement, bool hasWayIn) {
        if (placement != AuthorizationStagePlacement.Both) return null;
        return hasWayIn ? "wayIn" : "false";
    }
}
