using System.Data.Common;
using Elarion.Abstractions.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// Classifies EF Core's <see cref="DbUpdateConcurrencyException"/> as a <see cref="ConcurrencyFailureKind.StaleRow"/>
/// (ADR-0138): a save that affected fewer rows than it expected, because another command changed or removed the row.
/// </summary>
/// <remarks>
/// Since version 11 the Npgsql provider of EF Core also reports a serialization failure and a deadlock from
/// <c>SaveChanges</c> as a <see cref="DbUpdateConcurrencyException"/>, with the database's exception inside. EF raises
/// a genuine stale row without one, so an exception whose chain carries a <see cref="DbException"/> is left to the
/// classifier that reads the database's code: the code wins over the type, whatever order the classifiers are asked in.
/// </remarks>
internal sealed class StaleRowConcurrencyFailureClassifier : IConcurrencyFailureClassifier {
    public ConcurrencyFailureKind? Classify(Exception exception) {
        if (exception is not DbUpdateConcurrencyException)
            return null;

        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
            if (inner is DbException)
                return null;

        return ConcurrencyFailureKind.StaleRow;
    }
}
