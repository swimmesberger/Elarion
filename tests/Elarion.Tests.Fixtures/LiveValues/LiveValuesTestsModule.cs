using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Modules;

namespace Elarion.Tests.LiveValues;

/// <summary>The journal of the page on live values from a source that allows one reader (spec 0157, FR-031).</summary>
[AppModule("LiveValuesTests")]
public static partial class LiveValuesTestsModule;

/// <summary>A value of the source, under the source's own number.</summary>
public sealed record QuoteTick(long Seq, decimal Price);

/// <summary>What one symbol did since the last entry.</summary>
[Journal("quotes", Key = nameof(Symbol), KeepDays = 1)]
public sealed record QuoteTicks(string Symbol, IReadOnlyList<QuoteTick> Ticks);
