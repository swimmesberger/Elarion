namespace Elarion.AppPasswords;

/// <summary>
/// The app-password settings, bound by <c>AddElarionAppPasswords(configuration)</c> from the <see cref="SectionName"/>
/// section, for example <c>AppPasswords:MaxPerUser</c>.
/// </summary>
public sealed class AppPasswordOptions {
    /// <summary>The conventional configuration section: <c>AppPasswords</c>.</summary>
    public const string SectionName = "AppPasswords";

    /// <summary>The longest app-password name <see cref="IAppPasswords.CreateAsync(AppPasswordOwner, string, AppPasswordScope, AppPasswordCreateOptions?, CancellationToken)"/> accepts: 200 characters.</summary>
    public const int MaxNameLength = 200;

    /// <summary>
    /// The longest user id <see cref="IAppPasswords.CreateAsync(AppPasswordOwner, string, AppPasswordScope, AppPasswordCreateOptions?, CancellationToken)"/> accepts: 256 characters, the length ASP.NET Core
    /// Identity gives its keys, and the length of the stored column.
    /// </summary>
    public const int MaxUserIdLength = 256;

    /// <summary>The longest <see cref="SecretPrefix"/>: 32 characters.</summary>
    public const int MaxSecretPrefixLength = 32;

    /// <summary>The longest <see cref="RotationOverlap"/>, and the longest one a rotation may ask for: 365 days.</summary>
    public static readonly TimeSpan MaxRotationOverlap = TimeSpan.FromDays(365);

    /// <summary>
    /// The text every new secret starts with, so a leaked secret is recognisable to a secret scanner: up to 32 ASCII
    /// letters, digits, <c>-</c> or <c>_</c>. Default <c>elap_</c>. Only new secrets are affected: the stored hash covers
    /// the whole secret, so secrets issued under another prefix keep verifying.
    /// </summary>
    public string SecretPrefix { get; set; } = "elap_";

    /// <summary>
    /// How many app passwords (of any scope) one owner, a person or a service account, may hold; creating one more fails.
    /// Default 10. One that was replaced by a rotation does not count; an owner holds at most this many of those as well.
    /// One with a holder counts against <see cref="MaxHeldPerUser"/> instead.
    /// </summary>
    public int MaxPerUser { get; set; } = 10;

    /// <summary>
    /// How many app passwords with a <see cref="AppPasswordHolder"/>, such as those of agent sessions, one owner may hold;
    /// creating one more fails. Default 100. They do not count against <see cref="MaxPerUser"/>, so many short sessions do
    /// not keep a person from connecting a device. An owner holds at most this many replaced ones as well.
    /// </summary>
    public int MaxHeldPerUser { get; set; } = 100;

    /// <summary>The cap an app password counts against, by whether it has a holder.</summary>
    internal int MaxFor(AppPasswordHolder? holder) {
        return holder is null ? MaxPerUser : MaxHeldPerUser;
    }

    /// <summary>
    /// The shortest time between two writes of an app password's last use; a verification within it writes nothing.
    /// Default 15 minutes; <see cref="TimeSpan.Zero"/> writes on every use.
    /// </summary>
    public TimeSpan LastUseInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long a replaced app password keeps working after <see cref="IAppPasswords.RotateAsync(AppPasswordOwner, Guid, AppPasswordRotateOptions?, CancellationToken)"/>,
    /// unless the call says otherwise or it expires sooner. Default 24 hours; <see cref="TimeSpan.Zero"/> ends it at once.
    /// At most <see cref="MaxRotationOverlap"/>.
    /// </summary>
    public TimeSpan RotationOverlap { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The problems of the current values; empty when they are valid.</summary>
    internal IEnumerable<string> Validate() {
        if (SecretPrefix is null)
            yield return "AppPasswords:SecretPrefix must not be null.";
        else if (SecretPrefix.Length > MaxSecretPrefixLength || !AppPasswordSecrets.IsUrlSafe(SecretPrefix))
            yield return
                $"AppPasswords:SecretPrefix must be at most {MaxSecretPrefixLength} ASCII letters, digits, '-' or '_'.";
        if (MaxPerUser < 1)
            yield return "AppPasswords:MaxPerUser must be at least 1.";
        if (MaxHeldPerUser < 1)
            yield return "AppPasswords:MaxHeldPerUser must be at least 1.";
        if (LastUseInterval < TimeSpan.Zero)
            yield return "AppPasswords:LastUseInterval must not be negative.";
        if (!IsOverlap(RotationOverlap))
            yield return $"AppPasswords:RotationOverlap must be 0 to {MaxRotationOverlap.TotalDays} days.";
    }

    /// <summary>Whether a rotation may keep the replaced app password for <paramref name="overlap"/>.</summary>
    internal static bool IsOverlap(TimeSpan overlap) {
        return overlap >= TimeSpan.Zero && overlap <= MaxRotationOverlap;
    }
}
