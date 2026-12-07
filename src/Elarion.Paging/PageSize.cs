namespace Elarion.Paging;

/// <summary>
/// The page size rule both persistence tiers apply to a request: a size above the handler's maximum is clamped to
/// it, and a size below 1 is replaced by <see cref="Fallback"/>, itself capped at the maximum.
/// </summary>
public static class PageSize {
    /// <summary>The maximum page size a paging call applies when the handler passes none.</summary>
    public const int DefaultMax = 100;

    /// <summary>The size a request below 1 gets, capped at the handler's maximum.</summary>
    public const int Fallback = 20;

    /// <summary>The size a page is read with: <paramref name="requested"/> clamped to <paramref name="maxSize"/>.</summary>
    /// <param name="requested">The size the request asked for.</param>
    /// <param name="maxSize">The handler's maximum; a value below 1 counts as 1.</param>
    public static int Normalize(int requested, int maxSize) {
        if (maxSize < 1) maxSize = 1;

        return requested < 1 ? Math.Min(Fallback, maxSize) : Math.Min(requested, maxSize);
    }
}
