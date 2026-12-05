using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// A model builder that ignores every entity declared with a build action, which is the only form a Designer
/// file uses. Running a migration's <c>BuildTargetModel</c> against it yields the model the Designer file
/// builds once <see cref="DesignerSource.RemoveEntities"/> has rewritten it: the same statements run, minus
/// the ones that are removed from the text.
/// </summary>
internal sealed class EntityFreeModelBuilder : ModelBuilder {
    public override ModelBuilder Entity(string name, Action<EntityTypeBuilder> buildAction) => this;

    public override ModelBuilder Entity(Type type, Action<EntityTypeBuilder> buildAction) => this;

    public override ModelBuilder Entity<TEntity>(Action<EntityTypeBuilder<TEntity>> buildAction) => this;

    public override ModelBuilder SharedTypeEntity(string name, Type type, Action<EntityTypeBuilder> buildAction)
        => this;

    public override ModelBuilder SharedTypeEntity<TEntity>(
        string name, Action<EntityTypeBuilder<TEntity>> buildAction) => this;
}
