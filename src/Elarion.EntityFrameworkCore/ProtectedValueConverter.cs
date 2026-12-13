using Elarion.Abstractions.Protection;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Elarion.EntityFrameworkCore;

/// <summary>
/// Stores a <see cref="ProtectedValue"/> as its payload's text (spec 0056, ADR-0206). The generated
/// <c>ConfigureElarion</c> applies it to every <see cref="ProtectedValue"/> property of the context's discovered
/// entities; configure it yourself only for an entity no <c>[EntityConfiguration]</c> discovers.
/// </summary>
/// <remarks>
/// The converter moves the payload and nothing else: it never encrypts or decrypts, so it needs no service and is safe
/// in a model EF Core caches for the process. Encrypting is the application's, through <see cref="IColumnProtector"/>.
/// A column holding a text that is not a payload fails the read (<see cref="ProtectedValue.FromStored"/>).
/// </remarks>
/// <example>
/// <code>
/// builder.Property(x => x.Secret).HasConversion(ProtectedValueConverter.Instance);
/// </code>
/// </example>
public sealed class ProtectedValueConverter : ValueConverter<ProtectedValue, string> {
    /// <summary>The one instance; the converter holds no state.</summary>
    public static readonly ProtectedValueConverter Instance = new();

    /// <summary>Creates the converter; prefer <see cref="Instance"/>.</summary>
    public ProtectedValueConverter() : base(static value => value.Stored, static stored => ProtectedValue.FromStored(stored)) {
    }

    /// <summary>
    /// Maps the property <paramref name="propertyName"/> of <paramref name="entity"/> as a protected column, unless its
    /// configuration already declared a conversion. Called by the generated <c>ConfigureElarion</c>.
    /// </summary>
    /// <param name="entity">The entity's builder.</param>
    /// <param name="propertyName">The <see cref="ProtectedValue"/> property.</param>
    public static void Configure(EntityTypeBuilder entity, string propertyName) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrEmpty(propertyName);

        // A property EF Core took for a navigation (a class-typed member) becomes a property here: explicit configuration
        // replaces the convention's guess, and the convention's entity type for ProtectedValue is removed with it.
        var property = entity.Property(typeof(ProtectedValue), propertyName);
        if (property.Metadata.GetValueConverter() is not null ||
            property.Metadata.FindAnnotation("ValueConverterType") is not null)
            return;

        property.HasConversion(Instance);
    }
}
