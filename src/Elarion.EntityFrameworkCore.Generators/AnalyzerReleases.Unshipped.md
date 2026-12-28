### New Rules

 Rule ID  | Category                    | Severity | Notes
----------|-----------------------------|----------|----------------------------------------------------------------------------------------
 ELAUTH011 | Elarion.EntityFrameworkCore | Warning  | Rule cannot list the principals it admits
 ELEFC001 | Elarion.EntityFrameworkCore | Warning  | EntityConfiguration implements no IEntityTypeConfiguration<T>
 ELEFC002 | Elarion.EntityFrameworkCore | Warning  | Two entities map to the same DbSet property name; the colliding DbSet is not generated
 ELKEY001 | Elarion.EntityFrameworkCore | Error    | Keyset column does not match a property
 ELKEY002 | Elarion.EntityFrameworkCore | Error    | Keyset column type is not supported
 ELKEY003 | Elarion.EntityFrameworkCore | Error    | Keyset column must be non-nullable
 ELKEY004 | Elarion.EntityFrameworkCore | Warning  | Keyset may be non-deterministic
 ELKEY005 | Elarion.EntityFrameworkCore | Error    | Keyset class must be a top-level partial class
 ELRES001 | Elarion.EntityFrameworkCore | Error    | ResourceFilter property does not match a property
 ELRES002 | Elarion.EntityFrameworkCore | Error    | ResourceFilter property type is not supported
 ELRES003 | Elarion.EntityFrameworkCore | Error    | ResourceFilter class must be a top-level partial class
 ELRES004 | Elarion.EntityFrameworkCore | Error    | ResourceFilter declares no rules
 ELRES005 | Elarion.EntityFrameworkCore | Error    | ResourceFilter Shared rule requires ResourceTypeName
 ELRES006 | Elarion.EntityFrameworkCore | Error    | ResourceFilter Allow or Require names no rule
 ELTEN001 | Elarion.EntityFrameworkCore | Error    | [GenerateElarionTenantScoping] requires [GenerateDbSets]
