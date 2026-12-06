---
type: Research note
title: "Data-layer choices in other frameworks: schema direction, key statements, related rows, tests, seeds, SQLite, query files, auditing and the command line"
description: "What Rails, Laravel, Django, EF Core and Ecto, and the non-ORM tools sqlc, sqlx, Dapper, jOOQ, Prisma and Drizzle chose for nine questions the SQL tier page decides, with the reasons their own documents give, and where those precedents support, contradict or split on the page's proposals."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T21:25:00Z }
status: draft
sources:
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_migrations.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_querying.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_callbacks.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/testing.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/command_line.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_postgresql.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/configuring.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/8_0_release_notes.md
  - https://github.com/rails/rails/blob/8-1-stable/guides/source/7_1_release_notes.md
  - https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/persistence.rb
  - https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/relation.rb
  - https://github.com/rails/rails/blob/8-1-stable/railties/lib/rails/generators/rails/app/templates/bin/rails.tt
  - https://rubyonrails.org/2024/11/7/rails-8-no-paas-required
  - https://github.com/laravel/docs/blob/13.x/migrations.md
  - https://github.com/laravel/docs/blob/13.x/queries.md
  - https://github.com/laravel/docs/blob/13.x/eloquent.md
  - https://github.com/laravel/docs/blob/13.x/eloquent-relationships.md
  - https://github.com/laravel/docs/blob/13.x/database-testing.md
  - https://github.com/laravel/docs/blob/13.x/testing.md
  - https://github.com/laravel/docs/blob/13.x/dusk.md
  - https://github.com/laravel/docs/blob/13.x/seeding.md
  - https://github.com/laravel/docs/blob/13.x/database.md
  - https://github.com/laravel/docs/blob/13.x/artisan.md
  - https://github.com/laravel/docs/blob/11.x/releases.md
  - https://github.com/laravel/framework/blob/13.x/src/Illuminate/Foundation/Testing/RefreshDatabase.php
  - https://github.com/laravel/framework/blob/13.x/src/Illuminate/Foundation/Testing/LazilyRefreshDatabase.php
  - https://github.com/django/django/blob/stable/6.1.x/docs/topics/migrations.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/howto/legacy-databases.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/options.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/querysets.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/fields.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/instances.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/topics/db/fetch-modes.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/topics/testing/tools.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/topics/testing/overview.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/django-admin.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/settings.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/howto/initial-data.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/databases.txt
  - https://github.com/django/django/blob/stable/6.1.x/docs/ref/contrib/postgres/index.txt
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/index.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/managing.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/teams.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/applying.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/scaffolding/index.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/index.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/execute-insert-update-delete.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/concurrency.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/modeling/generated-properties.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/single-split-queries.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/related-data/index.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/related-data/lazy.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/testing/choosing-a-testing-strategy.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/testing/testing-with-the-database.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/modeling/data-seeding.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/samples/core/Modeling/DataSeeding/DataSeedingContext.cs
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/providers/sqlite/limitations.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/providers/sql-server/temporal-tables.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/logging-events-diagnostics/interceptors.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/cli/dotnet.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/cli/dbcontext-creation.md
  - https://www.npgsql.org/efcore/modeling/concurrency.html
  - https://www.npgsql.org/efcore/modeling/generated-properties.html
  - https://github.com/elixir-ecto/ecto/blob/master/lib/ecto.ex
  - https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/schema.ex
  - https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/repo.ex
  - https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/query.ex
  - https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/changeset.ex
  - https://github.com/elixir-ecto/ecto_sql/blob/master/lib/mix/tasks/ecto.gen.migration.ex
  - https://github.com/elixir-ecto/ecto_sql/blob/master/lib/mix/tasks/ecto.dump.ex
  - https://github.com/elixir-ecto/ecto_sql/blob/master/lib/mix/tasks/ecto.load.ex
  - https://github.com/elixir-ecto/ecto_sql/blob/master/lib/ecto/adapters/sql/sandbox.ex
  - https://github.com/phoenixframework/phoenix/blob/main/guides/ecto.md
  - https://github.com/phoenixframework/phoenix/blob/main/guides/testing/testing_contexts.md
  - https://github.com/phoenixframework/phoenix/blob/main/lib/mix/tasks/phx.gen.schema.ex
  - https://github.com/phoenixframework/phoenix/blob/main/installer/templates/phx_ecto/seeds.exs.eex
  - https://github.com/phoenixframework/phoenix/blob/main/installer/templates/phx_single/mix.exs.eex
  - https://github.com/elixir-lang/elixir/blob/main/lib/mix/lib/mix.ex
  - https://github.com/sqlc-dev/sqlc/blob/main/docs/index.md
  - https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/ddl.md
  - https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/generate.md
  - https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/analyze.md
  - https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/vet.md
  - https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/embedding.md
  - https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/update.md
  - https://github.com/launchbadge/sqlx/blob/main/README.md
  - https://github.com/launchbadge/sqlx/blob/main/FAQ.md
  - https://github.com/launchbadge/sqlx/blob/main/sqlx-cli/README.md
  - https://github.com/launchbadge/sqlx/blob/main/src/macros/mod.rs
  - https://github.com/DapperLib/Dapper/blob/main/Readme.md
  - https://github.com/DapperLib/Dapper.Contrib/blob/main/Readme.md
  - https://www.jooq.org/doc/latest/manual/code-generation/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/optimistic-locking/
  - https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/multiset-value-constructor/
  - https://www.prisma.io/docs/orm/v7/prisma-migrate/understanding-prisma-migrate/mental-model
  - https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/unsupported-database-features
  - https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/seeding
  - https://www.prisma.io/docs/orm/v7/prisma-client/queries/relation-queries
  - https://www.prisma.io/docs/orm/v7/prisma-client/queries/transactions
  - https://www.prisma.io/docs/orm/v7/prisma-client/using-raw-sql/typedsql
  - https://www.prisma.io/docs/orm/fundamentals/relations-and-joins
  - https://orm.drizzle.team/docs/migrations
  - https://orm.drizzle.team/docs/rqb-v2
  - https://www.hugsql.org/
  - https://github.com/paper-trail-gem/paper_trail/blob/master/README.md
  - https://github.com/collectiveidea/audited/blob/main/README.md
  - https://github.com/owen-it/laravel-auditing-doc/blob/main/general-configuration.md
  - https://github.com/django-commons/django-simple-history/blob/master/docs/common_issues.rst
  - https://www.postgresql.org/docs/current/trigger-definition.html
  - https://www.postgresql.org/docs/current/plpgsql-trigger.html
  - https://www.postgresql.org/docs/current/ddl-system-columns.html
---
# Data-layer choices in other frameworks

Scope: [The SQL tier as the main path](../sql-tier.md) decides what Elarion's generated SQL tier must gain, and
took several of its answers from what applications built on the framework do today. This note checks the same
decisions against what established frameworks and SQL tools chose, and against the reasons their own documents
give. It covers Ruby on Rails (Active Record), Laravel (Eloquent and the query builder), Django, EF Core and Ecto
with Phoenix, and the tools sqlc, sqlx, Dapper, jOOQ, Prisma and Drizzle where they address a question. It is
input for that page and decides nothing. Section 10 lists, per decision of the page, whether the precedents
support it, contradict it or are split.

Method: primary sources only, all read on 2026-12-05. For Rails, Laravel, Django, EF Core, Ecto, Phoenix, sqlc,
sqlx and Dapper the text was read in the first-party repository that the published documentation is built from;
for jOOQ, Prisma, Drizzle, HugSQL, Npgsql and PostgreSQL it was read on the first-party site. Each claim carries
the key of its source; the keys resolve to the URLs at the bottom. A sentence marked "(inferred)" is a conclusion
of this note, not a statement of a source. Section 11 lists what could not be verified.

Versions read: Rails 8.1 (`8-1-stable`), Laravel 13.x and the Laravel 11 release notes, Django 6.1
(`stable/6.1.x`), the EF Core documentation on `main` (it describes features up to EF Core 11), the Npgsql EF
provider pages (they mention version 11.0), Ecto and Ecto SQL on `master` (their `mix.exs` say 3.15.0 and
3.14.0), Phoenix on `main`, sqlc on `main`, sqlx on `main` (0.9.1), jOOQ 3.21, Prisma ORM 7 and one page of the
Prisma ORM 8 documentation, PostgreSQL 19. Drizzle, Dapper, HugSQL and the audit libraries state no version on
the pages read.

## 1. Which way the schema flows

| Tool | The developer writes | The tool derives | The generator's input | Left to the developer, per the tool's own documents |
|---|---|---|---|---|
| Rails [rails-migrations] | the migration (Ruby DSL) | the model's attributes at run time; `db/schema.rb` or `db/structure.sql` by inspecting the database | `generate migration` reads the migration's name and the `column:type` arguments on the command line | everything the arguments do not say; constructs outside the DSL go through `execute` |
| Laravel [laravel-migrations] | the migration (PHP `Schema` builder) | a schema file per connection with `schema:dump` | `make:migration` reads the migration's name | the whole body of the migration |
| Django [django-migrations] [django-options] | the model, with its indexes and constraints | the migration | `makemigrations` compares the models with the model state rebuilt from the migration files | data migrations; reading the result, "it's not perfect" |
| EF Core [ef-schemas] [ef-managing] | the model | the migration and `ModelSnapshot.cs` | `migrations add` compares the model with the snapshot | renames, data transformations, anything "EF Core isn't aware of" |
| Prisma 7 [prisma-mental] [prisma-unsupported] | the Prisma schema | SQL migration files | `migrate dev` compares the schema with the migration history, using a shadow database | stored procedures, triggers, views |
| Drizzle [drizzle-migrations] | the TypeScript schema, or the database | SQL migration files, or the TypeScript schema | `generate` reads schema changes; `pull` reads the database | not stated on the page read |
| Ecto [ecto-gen] [ecto-schema] | the migration and the schema module | nothing; `ecto.dump` writes a structure file | `ecto.gen.migration` creates a timestamped file | both descriptions |
| sqlc [sqlc-ddl] | the DDL, as a schema file or as migrations | the model structs | it "parses `CREATE TABLE` and `ALTER TABLE` statements" | the migrations themselves: "sqlc does not perform database migrations for you" |
| sqlx [sqlx-cli] | the migration (`.sql`) | nothing | `sqlx migrate add <name>` creates `migrations/<timestamp>_<name>.sql` | the whole script and the structs |
| jOOQ [jooq-codegen] | the database | tables, records, POJOs and DAOs as Java classes | a live database, SQL files (`DDLDatabase`), JPA entities or Liquibase files | not examined |

### What the generators that start from a name generate

- Rails: "Based on naming conventions and additional (optional) arguments it can also start fleshing out the
  migration." `bin/rails generate migration AddPartNumberToProducts part_number:string` writes an `add_column`
  because "Rails infers the target table from the migration name when it matches the `add_<columns>_to_<table>`
  or `remove_<columns>_from_<table>` patterns". Without arguments the `change` method is empty. Precision, a
  `NOT NULL` and a reference are written as modifiers on the command line (`'price:decimal{5,2}'`,
  `email:string!`, `supplier:references{polymorphic}`). The `model`, `resource` and `scaffold` generators write a
  `create_table` migration from the same kind of arguments [rails-migrations]. None of them reads a model or a
  database.
- Laravel: "Laravel will use the name of the migration to attempt to guess the name of the table and whether or
  not the migration will be creating a new table", and then "pre-fill the generated migration file with the
  specified table" [laravel-migrations]. It derives no column.
- Phoenix: `mix phx.gen.schema Blog.Post blog_posts title:string views:integer` writes a schema file and a
  migration file from one list of fields, once; "the generated migration can be skipped with `--no-migration`"
  [phoenix-gen-schema]. After that, Ecto's own generator "generates a migration" as a timestamped file
  [ecto-gen].

### What the generators that start from the model derive, and what they leave

- Django: "Your models will be scanned and compared to the versions currently contained in your migration files,
  and then a new set of migrations will be written out. Make sure to read the output to see what `makemigrations`
  thinks you have changed - it's not perfect, and for complex changes it might not be detecting what you expect."
  It writes a migration even for "options that don't affect the database". Indexes and constraints are part of
  the model (`Meta.indexes`, `Meta.constraints`), so the generator sees them. "Django can't automatically generate
  data migrations for you" [django-migrations] [django-options].
- EF Core: "While EF Core generally creates accurate migrations, you should always review the code". A renamed
  property becomes `DropColumn` and `AddColumn`, because "EF Core is generally unable to know when the intention
  is to drop a column and create a new one (two separate changes), and when a column should be renamed. If the
  above migration is applied as-is, all your customer names will be lost." Stored procedures, full-text search,
  functions, triggers and views go into an empty migration as raw SQL [ef-managing].
- Prisma: "The `prisma migrate dev` command automatically generates SQL migration files", and "Prisma Migrate uses
  a shadow database to detect a schema drift and generate new migrations". "Some database features cannot be
  represented in the Prisma schema, including but not limited to" stored procedures, triggers and views; for these
  the developer generates the migration with `--create-only` and edits the SQL before it is applied
  [prisma-mental] [prisma-unsupported].
- Prisma and Drizzle generate plain SQL files that the developer may edit. They are the closest precedent for a
  drafted SQL migration (inferred from the two pages).

### Both directions

- EF Core offers both and asks for a choice: "decide whether your EF Core model or the database schema is the
  source of truth", migrations for the first, reverse engineering for the second [ef-schemas]. After scaffolding
  there are two documented ways on. "Scaffold once only": the code "becomes normal code", and then either switch
  to migrations or update the entity types by hand, where "the only real challenge" is "a process to make sure
  that database changes are recorded or detected in some way". "Repeated scaffolding": this "will _overwrite_ any
  previously scaffolded code, meaning any changes made to entity types or EF configuration in that code will be
  lost", so "it is best not to modify it directly, but instead rely on partial classes and methods"
  [ef-scaffold].
- Drizzle names the two directions and lists six options under them: "Database first is when your database schema
  is a source of truth", with `drizzle-kit pull`; "Codebase first is when database schema in your codebase is a
  source of truth and is under version control", with `push`, `generate`, `migrate` and `export`
  [drizzle-migrations].
- Django's reverse direction is `inspectdb`: "This feature is meant as a shortcut, not as definitive model
  generation." It creates unmanaged models (`managed = False`) [django-legacy].
- No source read describes a tool that keeps one hand-edited model file and one hand-written migration in step by
  generating in both directions. Where both directions exist, the documents ask the developer to pick the source
  of truth.

### What the schema file, the dump and the snapshot are for

| Artefact | Written from | Used for |
|---|---|---|
| Rails `db/schema.rb`, `db/structure.sql` [rails-migrations] [rails-cli] | the database, after each migration run | creating a database without replaying migrations; a readable list of a model's attributes; a diff under version control; the reason old migrations may be deleted |
| Laravel `schema:dump` [laravel-migrations] | the database, through its command-line client | squashing: the file is run first when no migration has run, then the remaining migrations; `--prune` deletes the migration files |
| Ecto `ecto.dump`, `ecto.load` [ecto-dump] [ecto-load] | the database, through `pg_dump` or `mysqldump` | loading a structure file through `psql` or `mysql` |
| EF Core `ModelSnapshot.cs` [ef-managing] [ef-teams] | the model, when a migration is added | "to determine what changed when adding the next migration"; from EF Core 11 it records the latest migration ID so that diverged branches conflict in source control |
| Prisma shadow database [prisma-mental] | the migration history, replayed | drift detection and generating the next migration |

- Rails states the role of the file: "Migrations, mighty as they may be, are not the authoritative source for your
  database schema. **Your database remains the source of truth.**" Loading it "tends to be faster and less error
  prone" than replaying the history, because "old migrations may fail to apply correctly if those migrations use
  changing external dependencies or rely on application code which evolves separately from your migrations"
  [rails-migrations].
- Rails also states the limit of its own format: "`db/schema.rb` cannot express everything your database may
  support such as triggers, sequences, stored procedures, etc.", and constructs created with `execute` "may not be
  able to be reconstituted by the schema dumper". For those the format is switched to `:sql`, which dumps "using a
  tool specific to the database" (`pg_dump` for PostgreSQL) and "will create a perfect copy of the database's
  structure" [rails-migrations].
- EF Core has no squashing command: "EF Core doesn't currently provide an automated squashing command"; the
  documented manual procedure deletes the migrations folder and rewrites the history table, and "any custom
  migration code will be lost" [ef-managing]. Django's `squashmigrations` keeps the old files beside the squashed
  one until "all systems are upgraded" and removes them in a second release [django-migrations].

### The costs each direction documents

- Migration first (Rails): the model's attributes are "not in the model's code" and are "frequently spread across
  several migrations", which is why the schema file is recommended reading; schema files conflict when two
  branches migrate; the Ruby dump cannot express every database object [rails-migrations].
- Model first (Django): the generator has to be read and can miss the intent; data migrations are written by
  hand; a `RunPython` step must use the historical models, or "your migrations *may work initially* but will fail
  in the future when you try to rerun old migrations" [django-migrations].
- Model first (EF Core): review is required and a rename loses data unless corrected; "migrations aren't simply
  SQL scripts but also include a snapshot of the model", so two developers who add migrations in parallel can
  cause "various forms of corruption in later migrations"; a data step must not use "the current `DbContext` or
  entity CLR types", because "historical migrations must continue to compile and behave the same after those
  types are changed or removed" [ef-managing] [ef-teams].
- Database first (EF Core): "Not everything about a model can be represented using a database schema", for
  example inheritance, owned types and table splitting [ef-scaffold].

## 2. Key statements and partial updates without an ORM session

### Statements by key and partial updates

| Tool | By key | One column by key | Set-based | Upsert |
|---|---|---|---|---|
| Rails [rails-persistence] [rails-relation] [rails-callbacks] | `find`, `update`, `destroy` | `update_columns`, `update_column`: "Validations are skipped", "Callbacks are skipped", `updated_at` is written only with `touch: true` | `update_all`: "It does not instantiate the involved models and it does not trigger Active Record callbacks or validations", and it "will not automatically update `updated_at`/`updated_on` columns" | `upsert`, `upsert_all`: one `INSERT`, no callbacks or validations; `unique_by` is "(PostgreSQL and SQLite only)" |
| Laravel [laravel-queries] [laravel-eloquent] | `find`, `update`, `delete` on the model | `DB::table('users')->where('id', 1)->update(['votes' => 1])` | the same builder; a mass update through Eloquent fires no model events | `upsert(values, uniqueBy, update)`; `updateOrInsert` |
| Django [django-instances] [django-querysets] | `save()`, `delete()` | `save(update_fields=["name"])` | `QuerySet.update()`: "does not call any `save()` methods on your models, nor does it emit the `pre_save` or `post_save` signals" | `bulk_create(update_conflicts=True, update_fields=…, unique_fields=…)`; `update_or_create()` |
| EF Core [ef-saving] [ef-execute] | tracked entity and `SaveChanges` | `ExecuteUpdate` with a key predicate | `ExecuteUpdate`, `ExecuteDelete` | none on the pages read |
| Ecto [ecto-repo] [ecto-schema] | `Repo.get`, `Repo.update`, `Repo.delete` | `Repo.update` with a changeset; `Repo.update_all` | `Repo.update_all` | `Repo.insert` with `:on_conflict` and `:conflict_target` |
| Dapper.Contrib [dapper-contrib] | `Get<T>(id)`, `Insert`, `Update`, `Delete`, `DeleteAll` | hand-written SQL | hand-written SQL | none |
| jOOQ [jooq-crud] | `store()`, `delete()`, `refresh()` on an `UpdatableRecord`, generated "for every table that has a primary key" | not examined | the DSL | not examined |
| sqlc [sqlc-update] [sqlc-generate] | a hand-written, named query per statement | the same | the same | the same |
| sqlx [sqlx-readme] | hand-written SQL in `query!` | the same | the same | the same |

- Dapper.Contrib is the closest shape to generated key statements over plain SQL. It marks the key with an
  attribute and separates the two origins of a key: "`[Key]` should be used for database-generated keys (e.g.
  autoincrement columns), while `[ExplicitKey]` should be used for explicit keys generated in code". `[Computed]`
  marks a property that "is computed and should not be part of updates" [dapper-contrib].
- EF Core recommends the statement form for a known single change: "If you already know exactly which entities you
  wish to modify and how you wish to change them, use `ExecuteUpdate` and `ExecuteDelete`" [ef-saving].
- Every framework documents that its partial and set-based forms go past the machinery of the full save: Rails
  lists eighteen methods that skip callbacks, among them `update_column`, `update_columns`, `update_all`,
  `insert_all`, `upsert` and `delete_all`, and warns that "there may be important business rules and application
  logic in callbacks that you do not want to bypass" [rails-callbacks]; Laravel: "the `saving`, `saved`,
  `updating`, and `updated` model events will not be fired for the updated models. This is because the models are
  never actually retrieved" [laravel-eloquent]; EF Core: `ExecuteUpdate` and `ExecuteDelete` "are completely
  unaware of EF's change tracker", and "cannot automatically apply concurrency control" [ef-execute].
- Composite keys: "'Composite' primary keys are not supported by Eloquent models" [laravel-eloquent]. Ecto
  "supports composite primary keys" with `primary_key: true` on each field [ecto-schema]. The Rails migrations
  guide has a section on composite primary keys [rails-migrations].
- Insert or update decided by the framework: Django's `save()` runs an `UPDATE` when the primary key is set and an
  `INSERT` when it is not or when the `UPDATE` matched nothing, with a different rule when the key has a default,
  and the page calls the explicit key on a new object "the one gotcha" [django-instances]. EF Core generates a key
  value "if a value isn't provided by the application" [ef-generated]. Dapper.Contrib, Ecto and the SQL tools keep
  insert and update as separate calls.

### Optimistic locking

| Tool | Mechanism | A conflict is |
|---|---|---|
| Rails [rails-querying] | an integer column `lock_version` (the name can be changed), incremented by Active Record on every update | `ActiveRecord::StaleObjectError`, raised |
| EF Core [ef-concurrency] | a concurrency token: generated by the database (SQL Server `rowversion`) or managed by the application; compared on update and on delete during `SaveChanges` | reported at save; `ExecuteUpdate` returns the row count and the application checks it |
| Npgsql [npgsql-concurrency] | a `uint` property mapped to the system column `xmin` | as EF Core |
| Ecto [ecto-changeset] [ecto-repo] | `optimistic_lock(:lock_version)` on the changeset, integer by default, also for deletes; any type with a custom incrementer | `Ecto.StaleEntryError`, raised; `:stale_error_field` puts it into the returned changeset instead and "can be used to avoid raising" |
| jOOQ [jooq-lock] | the setting `executeWithOptimisticLocking`; with a generated version or timestamp column it "adds a WHERE-clause to the UPDATE", without one it runs `SELECT .. FOR UPDATE` first | `DataChangedException` |
| Laravel | none found: the word "optimistic" does not occur on the query builder, Eloquent and database pages, which document `sharedLock` and `lockForUpdate` [laravel-queries] [laravel-eloquent] [laravel-database] | |
| Django | none found: the word does not occur in the queryset and instance references; `select_for_update()` is the documented lock [django-querysets] [django-instances] | |
| Prisma [prisma-tx] | not built in: "This section describes how to build your own optimistic concurrency control." | |

- Npgsql on `xmin`: "PostgreSQL doesn't have such auto-updating columns - but there is one feature that can be
  used for concurrency token. All PostgreSQL tables have a set of implicit and hidden system columns, among which
  xmin holds the ID of the latest updating transaction. Since this value automatically gets updated every time the
  row is changed, it is ideal for use as a concurrency token." [npgsql-concurrency]. PostgreSQL describes `xmin`
  as "the identity (transaction ID) of the inserting transaction for this row version", where "each update of a
  row creates a new row version", and notes that transaction IDs are 32-bit and can wrap around
  [pg-system-columns].
- SQLite has no counterpart in EF Core: "Database-generated concurrency tokens" are among the concepts "not
  supported by the SQLite provider" [ef-sqlite].

### Who generates the key

| Tool | Default key | UUID keys |
|---|---|---|
| Rails [rails-migrations] [rails-pg] | "auto-incrementing integers" | `id: :uuid` with the database default `gen_random_uuid()` |
| Laravel [laravel-eloquent] | "an incrementing integer value" | the `HasUuids` trait generates the value in the application: "By default, the `HasUuids` trait will generate UUIDv7 identifiers"; `HasUlids` for ULIDs |
| Django [django-settings] [django-fields] | `BigAutoField` (`DEFAULT_AUTO_FIELD`) | `UUIDField`: "The database will not generate the UUID for you, so it is recommended to use `default`", shown with `uuid.uuid4` |
| EF Core [ef-generated] [npgsql-generated] | by convention a value is generated for a non-composite key of type `short`, `int`, `long` or `Guid` | on SQL Server "the provider automatically performs value generation client-side, using an algorithm to generate optimal sequential GUID values"; Npgsql: "a GUID is generated client-side by the EF provider", and "from version 9.0 and onwards, these GUIDs are sequential (version 7)" |
| Ecto [ecto-schema] | `{:id, :id, autogenerate: true}`: "the database will be responsible for auto-generation of the id" | `{:id, :binary_id, autogenerate: true}` generates in the application, "the default UUID v4"; version 7 with `{:id, Ecto.UUID, autogenerate: [version: 7]}` |
| Dapper.Contrib [dapper-contrib] | `[Key]`, generated by the database | `[ExplicitKey]`, generated in code |

- The default key in all five frameworks is an integer the database assigns and the framework reads back. For UUID
  keys four of the five generate the value in the application; Rails leaves it to a database default.
- Reasons given. Rails: UUIDs suit "distributed systems" and do not "expose information about the total number of
  records", but "will have worse performance for writes and reads compared with integer primary keys and foreign
  keys" [rails-migrations]. Laravel: UUIDv7 values "are more efficient for indexed database storage because they
  can be sorted lexicographically" [laravel-eloquent]. Npgsql: random version 4 GUIDs "perform significantly worse
  with database indexes", and "generating Guid values in the database causes an additional network roundtrip when
  a principal and a dependent are inserted in the same SaveChanges" [npgsql-generated].
- Values the database assigns are read back where they exist: Rails `insert_all` and `upsert_all` take
  `returning:` [rails-relation]; Ecto's `:read_after_writes` uses "the RETURNING option", and "for this reason,
  MySQL does not support this option" [ecto-schema].

## 3. Related rows without lazy loading

| Tool | Default strategy | Other strategies | Lazy loading |
|---|---|---|---|
| Rails [rails-querying] | `includes`: a second query, `WHERE authors.id IN (…)`; it switches to a `LEFT OUTER JOIN` when a condition references the association | `preload` (always "one query per association"), `eager_load` (always a `LEFT OUTER JOIN`) | on by default; `strict_loading` raises `StrictLoadingViolationError` |
| Laravel [laravel-relationships] | `with`: "only two queries will be executed" | joins through the query builder | on by default; `Model::preventLazyLoading()` throws; `automaticallyEagerLoadRelationships()` batches instead |
| Django [django-querysets] [django-fetch] | `select_related`: a join, only for foreign-key and one-to-one relations; `prefetch_related`: "a separate lookup for each relationship, and does the 'joining' in Python" | | on by default (`FETCH_ONE`); from 6.1 a fetch mode can change it, "making it more efficient or even blocking it" |
| EF Core [ef-split] [ef-related] [ef-lazy] | `Include`: one query with joins, "single query mode by default" | `AsSplitQuery`, one query per collection | opt-in, through a proxies package |
| Ecto [ecto-query] [ecto] | `preload`: "a separate query returning all comments associated with the given posts" | a join named in the preload fetches "in a single query" | none: "Ecto does not lazy load associations" |
| Prisma 7 [prisma-relations-v7] | `join` "(default): Uses a database-level `LATERAL JOIN` (PostgreSQL) or correlated subqueries (MySQL)", with "JSON aggregation on the database level"; the feature is marked Preview | `query`: "multiple queries to the database (one per table)", joined in the application | none on the page read |
| Prisma 8 [prisma-relations-8] | "one SQL statement, which reads the relation with a correlated subquery" | | |
| Drizzle [drizzle-rqb] | "a single SQL statement is outputted by Drizzle"; its example shows `LEFT JOIN LATERAL` and `json_agg` | | |
| jOOQ [jooq-multiset] | `MULTISET`, a nested collection per row; "hardly any dialect supports the MULTISET constructor natively", so it is "emulated using SQL/JSON or SQL/XML", `JSONB_AGG` on PostgreSQL | joins | |
| Dapper [dapper] | none; two tools | multi mapping "allows you to map a single row to multiple objects" over a join; `QueryMultiple` reads "multiple result grids in a single query" | |
| sqlc [sqlc-embed] | none; `sqlc.embed` maps a joined row to embedded structs, one row per child | | |

The trade-offs the documents give:

- Django on why a to-many relation is not joined: "to avoid the much larger result set that would result from
  joining across a 'many' relationship, `select_related` is limited to single-valued relationships"
  [django-querysets].
- EF Core on its own default: two collections at the same level give a cross product, "cartesian explosion", and
  "since it may cause performance issues, EF Core generates a warning" for it. On the alternative: "While most
  databases guarantee data consistency for single queries, no such guarantees exist for multiple queries", and
  "each query currently implies an additional network roundtrip" [ef-split].
- Prisma on JSON aggregation against separate queries: "The `join` strategy (default) will be more effective in
  most scenarios." It "uses a combination of `LATERAL JOINs` and JSON aggregation to reduce redundancy in result
  sets and delegate the work of transforming the query results into the expected JSON structures on the database
  server". The other strategy is for a team that wants "to save resources on the database server"
  [prisma-relations-v7].
- Ecto on lazy loading: "While lazily loading associations may sound convenient at first, in the long run it
  becomes a source of confusion and performance issues." [ecto]. Rails, Laravel and Django each ship a switch that
  turns lazy loading into an error.

The four frameworks with the longest history (Rails, Laravel, Django for to-many relations, Ecto) default to a
second query by keys. EF Core defaults to a join and warns about it. The SQL-first tools that appeared later
(jOOQ's `MULTISET`, Prisma, Drizzle) default to one statement with JSON aggregation. Dapper offers the join and
the multiple-result batch and no default.

## 4. Tests against a database

| Framework | Isolation per test | Schema of the test database | Parallel runs | For code that commits |
|---|---|---|---|---|
| Rails [rails-testing] | "Rails automatically wraps tests in a database transaction that is rolled back once completed" | the test helper loads `db/schema.rb` or `db/structure.sql` and raises when migrations are pending | `parallelize(workers:)`: "Active Record automatically handles creating a database and loading the schema into the database for each process", named `test-database-0`, `-1`; not below 50 tests | `self.use_transactional_tests = false`, and "you have to clean up any data tests create" |
| Laravel [laravel-dbtesting] [laravel-refresh] [laravel-testing] [laravel-dusk] | `RefreshDatabase` "will only execute the test within a database transaction" | the trait "does not migrate your database if your schema is up to date"; in the source it runs `migrate:fresh` once per process and then only opens transactions | `php artisan test --parallel`: "Laravel automatically handles creating and migrating a test database for each parallel process", `your_db_test_1`; the databases persist between runs | `DatabaseMigrations` or `DatabaseTruncation`, "significantly slower"; browser tests "should never use the `RefreshDatabase` trait" |
| Django [django-test-tools] [django-test-overview] [django-admin] [django-settings] | `TestCase` wraps "two nested `atomic()` blocks: one for the whole class and one for each test" | a blank database `test_<name>` is created and migrated, and destroyed after the run; `--keepdb` keeps it; `TEST: MIGRATE: False` skips migrations; in memory on SQLite | `--parallel`: "Each process gets its own database" | `TransactionTestCase` "resets the database after the test runs by truncating all tables" |
| Ecto, Phoenix [ecto-sandbox] [phoenix-testing] [phoenix-mix] | the sandbox pool wraps each checked-out connection in a transaction, rolled back at the end of the test | the generated `test` alias runs `ecto.create --quiet` and `ecto.migrate --quiet` | `async: true`, many tests in one database at once; "only PostgreSQL supports concurrent tests while running the SQL Sandbox" | shared mode, in which "tests can no longer run concurrently" |
| EF Core [ef-test-db] | documented as a pattern, not shipped: a transaction per test that is never committed | `EnsureDeleted` and `EnsureCreated` in a fixture the application writes | read-only and transaction-wrapped tests run in parallel against one database | a second fixture with a `Cleanup` method and no parallel runs; the page points to the third-party `respawn` package |

- All four full frameworks ship the fixture, and its default is the same in all four: one rolled-back transaction
  per test. Django adds a transaction per class for shared data (`setUpTestData`). The unit that gets a database
  of its own is the parallel worker process, never the test class. None of the pages read mentions a template
  database or a clone per class; Django's `TEST: TEMPLATE` setting only names the PostgreSQL template a test
  database is created from [django-settings].
- All four document the limit of the transaction and ship a second mode for it. Django: "you cannot test that a
  block of code is executing within a transaction, as is required when using `select_for_update()`"
  [django-test-tools]. Rails: threads that open transactions "can block each other because they are already nested
  under the implicit test transaction" [rails-testing]. Ecto: concurrent transactional tests can deadlock, on
  PostgreSQL too [ecto-sandbox].
- What ships beside the fixture: Rails fixtures (YAML files loaded into the test database) [rails-testing];
  Laravel model factories and `$this->seed()` [laravel-dbtesting]; Django fixtures on the test case and
  `setUpTestData` [django-test-tools]; a Phoenix application has a `DataCase` module of its own, a case template
  whose setup starts the sandbox [phoenix-testing].
- EF Core's guidance on stand-ins. On the in-memory provider: "Doing so is **highly discouraged**"; it "has all
  the disadvantages of SQLite, along with a few more - and offers no advantages in return". On SQLite in place of
  another database: "testing against SQLite does not guarantee the same results as against SQL Server, or any
  other database", so "we recommend either writing your tests against your real database, or if using a test
  double is an absolute necessity, taking onboard the cost of a repository pattern". On speed: "EF Core itself
  contains over 30,000 tests against SQL Server alone; these complete reliably in a few minutes"
  [ef-test-strategy]. EF Core ships no fixture; the page shows how to write one on xUnit [ef-test-db].
- Laravel's `LazilyRefreshDatabase` exists in the framework source and defers the refresh until the first query;
  it is not on the documentation pages read [laravel-lazyrefresh].

## 5. Seeds

| Framework | Where seed data lives | When it runs | Required data and development data | Idempotent |
|---|---|---|---|---|
| Rails [rails-migrations] | `db/seeds.rb` | `db:seed`; inside `db:setup`; `db:prepare` loads it once, when it creates the database or the tables; `db:seed:replant` truncates and reloads | one file for "development and test environments, or when setting up initial data for production" | required: "The code here should be idempotent so that it can be executed at any point in every environment." |
| Laravel [laravel-seeding] [laravel-dbtesting] | seeder classes in `database/seeders`, usually filled through model factories | `db:seed`, `migrate:fresh --seed`, `$this->seed()` in a test | not separated; one seeder is chosen with `--class`. In production the command asks first, because "some seeding operations may cause you to alter or lose data" | not stated |
| Django [django-initial] | a data migration, or a fixture | a data migration runs once, as a versioned step, also for the test database; a fixture is loaded with `loaddata` and "isn't loaded automatically" | by mechanism: "To automatically load initial data for an app, create a data migration" | `loaddata` reloads and will "wipe out any changes you've made" to rows it created |
| EF Core [ef-seeding] [ef-seeding-sample] | `UseSeeding` and `UseAsyncSeeding` (EF 9); `HasData` in the model | `UseSeeding` on `EnsureCreated`, `Migrate` and `dotnet ef database update`, "even if there are no model changes and no migrations were applied"; `HasData` as part of a generated migration | by mechanism: `HasData` for "static data that's not expected to change outside of migrations", `UseSeeding` among others for "temporary data for testing" and "data that depends on database state" | the sample queries for the row before it inserts; the page does not state a rule |
| Phoenix [phoenix-seeds] [phoenix-mix] | `priv/repo/seeds.exs`, a script | in the `ecto.setup` alias, after `ecto.create` and `ecto.migrate` | not separated | not stated |
| Prisma 7 [prisma-seeding] | a seed script | "seeding is only triggered explicitly by running `npx prisma db seed`"; automatic seeding during `migrate dev` and `migrate reset` "has been removed" | not examined | not examined |

- EF Core renamed `HasData`: it "used to be referred to as 'data seeding'. This naming sets incorrect
  expectations, as the feature has a number of limitations and is only appropriate for specific types of data.
  That is why we decided to rename it to 'model managed data'." [ef-seeding].
- EF Core on seeding when the application starts. `UseSeeding` is "protected by the migration locking mechanism to
  prevent concurrency issues" [ef-seeding] [ef-applying]. For seeding code the application runs by itself the page
  warns: "The seeding code should not be part of the normal app execution as this can cause concurrency issues
  when multiple instances are running and would also require the app having permission to modify the database
  schema." [ef-seeding].
- EF Core on migrating when the application starts: since EF Core 9 a database-wide lock protects it, "so this can
  be acceptable for applications that prefer simple deployment"; "a separate migration deployment step is still
  preferred when review, least-privilege credentials, coordinated rollout, or high availability is important"
  [ef-applying].
- Rails advises against moving data in migration files ("it is generally not advised to perform data migrations
  using migration files"), for three reasons: schema and data changes "have different lifecycles", data changes
  are "hard to rollback safely", and they "may lock your tables" [rails-migrations]. Django takes the opposite
  position for initial data and puts it into a data migration [django-initial].

Two models separate required data from other data by mechanism: Django (a versioned data migration against a
fixture) and EF Core (model managed data in a migration against a seeding delegate). Rails, Laravel and Phoenix
have one seed entry point and leave the separation to the application. Only Rails states idempotency as a rule.

## 6. SQLite as a production database

- Rails 7.1 added "modern, performant defaults for `SQLite3` database connections" [rails-71]. The Rails 8.0
  announcement of 2024-11-07 says that with Solid Cable, Solid Cache and Solid Queue jobs, caching and WebSockets
  "can be done with SQLite", and that "a bunch of work has gone into making the SQLite adapter and Ruby driver
  suitable for real production use in Rails 8", naming "proper defaults like WAL and IMMEDIATE mode" and
  "thousands of installations" of two products that run on it. The same text places it: Solid Queue's
  `FOR UPDATE SKIP LOCKED` path is "for high-performance installations", and "for more modest needs, it also works
  with SQLite" [rails-8-post] [rails-80].
- The limit Rails documents is one sentence in the configuration guide: "While Rails better configures SQLite for
  production workloads, a busy production environment may overload SQLite." SQLite is the default for a new
  application "because it is a zero configuration database that just works" [rails-config].
- Laravel 11: "By default, new Laravel applications use SQLite for database storage, as well as the `database`
  driver for Laravel's session, cache, and queue. This allows you to begin building your application immediately
  after creating a new Laravel application". The release notes make no statement about production, and the pages
  read give no limit beyond the notes on single features below [laravel-11].
- Django states the opposite about its own SQLite support. On migrations: "It is not recommended that you run and
  migrate SQLite in a production environment unless you are very aware of the risks and its limitations; the
  support Django ships with is designed to allow developers to use SQLite on their local machines to develop less
  complex Django projects without the need for a full database." The reason is that "SQLite has very little
  built-in schema alteration support", so Django rebuilds the table, which "can be slow and occasionally buggy"
  [django-migrations]. On concurrency: "SQLite is meant to be a lightweight database, and thus can't support a
  high level of concurrency" [django-databases].
- EF Core has a page of SQLite limits: no schemas, no sequences, no database-generated concurrency tokens;
  comparison and ordering of `DateTimeOffset`, `TimeSpan` and `ulong` evaluated on the client; eleven migration
  operations that need a table rebuild, which is only possible for objects that are part of the model; no
  idempotent migration scripts, because SQLite has no procedural language [ef-sqlite].

Features that work on some databases only, and how that is documented:

| Tool | Examples | Form of the note |
|---|---|---|
| Rails | a guide of PostgreSQL-only types and features [rails-pg]; `unique_by` "(PostgreSQL and SQLite only)" [rails-relation]; a setting "supported by PostgreSQL and SQLite only" [rails-config] | a provider guide, and a parenthesis at the option |
| Laravel | "Lateral joins are currently supported by PostgreSQL, MySQL >= 8.0.14, and SQL Server"; "Full text where clauses are currently supported by MariaDB, MySQL, and PostgreSQL" [laravel-queries]; schema squashing "only available for the MariaDB, MySQL, PostgreSQL, and SQLite databases" [laravel-migrations] | a note or warning at the feature |
| Django | `django.contrib.postgres` [django-postgres]; `select_for_update()` on `postgresql`, `oracle` and `mysql`, with `NotSupportedError` for an option a backend lacks [django-querysets] | a module per provider; per-backend sentences; an exception at run time |
| EF Core | SQLite limits [ef-sqlite]; `xmin` in Npgsql [npgsql-concurrency]; temporal tables in SQL Server [ef-temporal] | a page per provider |
| Ecto | concurrent sandbox tests on PostgreSQL only [ecto-sandbox]; `:read_after_writes` not on MySQL [ecto-schema] | a section in the module documentation |
| sqlc | the database-backed analyzer "currently supports PostgreSQL" [sqlc-generate] | a sentence at the feature |
| Prisma 7 | relation joins on PostgreSQL, CockroachDB and MySQL [prisma-relations-v7]; TypedSQL needs manually described argument types on SQLite [prisma-typedsql] | a sentence at the feature |

Django states the policy behind its module: "Django is, and will continue to be, a database-agnostic web
framework", yet "real world projects written using Django need not be database-agnostic" [django-postgres]. Every
tool read ships features that one of its databases lacks, and documents the gap where the feature is described.
None of the sources read holds a rule that a feature must behave the same on every supported database.

## 7. Queries in files versus inline

| Tool | Where the query is written | Checked before run time |
|---|---|---|
| sqlc [sqlc-generate] [sqlc-update] | `.sql` files, one named query per annotation (`-- name: UpdateAuthorBios :exec`); "Your schema and queries are stored in separate SQL files." | yes, at generation |
| HugSQL [hugsql] | `.sql` files | not examined |
| Prisma TypedSQL [prisma-typedsql] | `.sql` files in `prisma/sql` | yes, at generation, against a database |
| sqlx [sqlx-readme] [sqlx-macros] | inline in `query!`; `query_file!` "if you want to define the SQL query out-of-line" | yes, at compile time |
| Dapper [dapper] | inline strings | no |
| jOOQ [jooq-codegen] | inline, as a Java DSL over generated classes | by the Java compiler |

Reasons the tools give:

- HugSQL: "SQL is the right tool for the job when working with a relational database! HugSQL uses simple
  conventions in your SQL files to define database functions in your Clojure namespace, creating a clean
  separation of Clojure and SQL code." [hugsql].
- Prisma TypedSQL: queries "that are compatible with any SQL console and Prisma Client" [prisma-typedsql].
- sqlx, for SQL as text and against a builder: it offers "compile-time checked queries without a DSL"; it "does
  not, however, do this by providing a Rust API or DSL (domain-specific language) for building queries. Instead,
  it provides macros that take regular SQL as input and ensure that it is valid for your database"
  [sqlx-readme]. sqlx gives no reason for inline against a file; it has both forms with the same check.
- sqlc states the workflow, not a reason: "You write SQL queries", "You run sqlc to generate Go code", "You write
  application code that calls the methods sqlc generated" [sqlc-index]. Dapper's README gives no reason.

How the two checkers work:

- sqlx prepares against a live database: "SQLx connects to your development DB at compile time to have the
  database itself verify (and return some info on) your SQL queries." `DATABASE_URL` must point to a database that
  "does not have to contain any data but must be the same kind (MySQL, Postgres, etc.) and have the same schema as
  the database you will be connecting to at runtime" [sqlx-readme]. Offline mode: `cargo sqlx prepare` "saves
  query metadata to `.sqlx` in the current directory. … Check this directory into version control and an active
  database connection will no longer be needed to build your project"; `cargo sqlx prepare --check` compares the
  two in CI [sqlx-cli].
- sqlx on why it does not parse SQL: that would be "effectively reimplementing a good chunk of the database
  server's frontend, _and_ maintaining and ensuring correctness of that reimplementation, including bugs and
  idiosyncrasies, for the foreseeable future, for _every_ database we intend to support", and for migrations it
  "would need to simulate all the schema-changing effects of those migrations" [sqlx-faq].
- sqlc does what sqlx declines to do. "By default, sqlc runs its analysis using a built-in query analysis engine.
  While fast, this engine can't handle some complex queries and type-inference." It reads the schema from DDL or
  migration files and needs no database. A database-backed analyzer is optional and "currently supports
  PostgreSQL, with MySQL and SQLite support planned" [sqlc-generate] [sqlc-ddl]. Preparing against a database is a
  lint rule: `sqlc/db-prepare` "will attempt to prepare each of your queries against the connected database and
  report any failures", and the database "must have an up-to-date schema", because "`sqlc` does not apply schema
  migrations to your database" [sqlc-vet].
- Both need the statement as one fixed text. sqlx: "The query must be a string literal, or concatenation of string
  literals using `+` (useful for queries generated by macro), or else it cannot be introspected (and thus cannot
  be dynamic …" [sqlx-macros]. Prisma: "TypedSQL does not natively support constructing SQL queries with
  dynamically added columns" [prisma-typedsql]. In sqlc a query is a named statement in a file.
- What a prepare returns differs by database. sqlx: "the extent of SQL verification you get from the query macros
  depends on the database". On PostgreSQL it runs `EXPLAIN (VERBOSE, FORMAT JSON)` to infer which columns can be
  null, and "this inference isn't perfect"; on SQLite the driver "will pull the bytecode of the prepared statement
  and step through it" [sqlx-readme] [sqlx-faq]. Prisma TypedSQL needs argument types described by hand on SQLite
  [prisma-typedsql]. sqlc's database-backed analyzer has no SQLite support [sqlc-generate].

## 8. Change auditing

| Mechanism | Hangs on | Sees a set-based or raw statement |
|---|---|---|
| PaperTrail (Rails) [papertrail] | "`has_paper_trail` installs callbacks for the specified lifecycle events": create, destroy, touch, update | no (inferred): Rails lists `update_column`, `update_columns`, `update_all`, `insert_all`, `upsert_all`, `delete` and `delete_all` among the methods that skip callbacks [rails-callbacks]. The README does not say so |
| `audited` (Rails) [audited] | callbacks: "a new audit is created for any Create, Update, Touch (Rails 6+) or Destroy action" | no (inferred, as above). The README does not say so |
| `owen-it/laravel-auditing` [laravel-auditing] | Eloquent events | no (inferred): Laravel says a mass update or delete through Eloquent dispatches no model events [laravel-eloquent]. The pages read do not say so; they say that events "fired from a **Job** or from the **console**" are not audited by default |
| django-simple-history [simple-history] | the `post_save` signal | no, and it says so: "for certain bulk operations, such as bulk_create, bulk_update, and queryset updates, signals are not sent, and the history is not saved automatically"; it ships `bulk_create_with_history` as a work-around |
| EF Core `SaveChanges` interceptor [ef-interceptors] [ef-execute] | `SaveChanges` | no (inferred): `ExecuteUpdate` and `ExecuteDelete` "are completely unaware of EF's change tracker". The interceptor page calls its audit sample "not intended to be a robust auditing solution" |
| PostgreSQL trigger [pg-triggers] [pg-plpgsql-trigger] | the table | yes for row changes: "With a per-row trigger, the trigger function is invoked once for each row that is affected by the statement". "Triggers on TRUNCATE may only be defined at statement level" |
| SQL Server temporal table [ef-temporal] | the table | yes: they "automatically keep track of all data ever stored in a table, even after that data has been updated or deleted", in "a parallel 'history table'" |

- PostgreSQL's own manual carries the pattern: "A PL/pgSQL Trigger Function for Auditing", which "ensures that any
  insert, update or delete of a row in the emp table is recorded (i.e., audited) in the emp_audit table"
  [pg-plpgsql-trigger].
- Every application-level mechanism read depends on a per-object hook of the ORM. Of the four libraries only
  django-simple-history states which statements it misses; for the other three the gap follows from the
  framework's documentation of the hook.
- The two mechanisms that see every row change live in the database. Neither knows the application's caller
  unless the application hands it over; the PostgreSQL example records `current_user`, the database role
  [pg-plpgsql-trigger].

## 9. One command line

| Tool | What it is | What lives in it | How it finds the application |
|---|---|---|---|
| `bin/rails` [rails-cli] [rails-bin] | a script generated into the application | `generate`, `console`, `server`, `test`, `dbconsole`, `routes`, `runner`, and the `db:*` commands: `create`, `drop`, `migrate`, `rollback`, `prepare`, `reset`, `schema:dump`, `schema:load`, `seed`, `seed:replant`, `setup`, `fixtures:load` | the script sets `APP_PATH` to `../config/application` relative to its own file |
| `artisan` [laravel-artisan] [laravel-migrations] [laravel-seeding] [laravel-testing] | a script that "exists at the root of your application" | `make:*`, `migrate`, `migrate:fresh`, `migrate:status`, `schema:dump`, `db:seed`, `test`, `tinker`, and the application's own commands | it is part of the application |
| `manage.py` [django-admin] | a file "automatically created in each Django project" | `makemigrations`, `migrate`, `sqlmigrate`, `showmigrations`, `inspectdb`, `loaddata`, `dumpdata`, `test`, and each installed application's commands | it "sets the `DJANGO_SETTINGS_MODULE` environment variable so that it points to your project's `settings.py` file" |
| `mix` [mix] [ecto-gen] [phoenix-mix] | the build tool of the language | `compile`, `test`, `run`; the tasks of dependencies: `ecto.create`, `ecto.migrate`, `ecto.gen.migration`, `ecto.dump`, `ecto.load`, `phx.gen.schema`; aliases the project defines, such as `ecto.setup` and `ecto.reset` | the project is the `mix.exs` of the directory; a repository "must be set under `:ecto_repos` in the current app configuration or given via the `-r` option" |
| `dotnet ef` [ef-cli] [ef-design] | a separately installed tool | `database drop`, `database update`, `dbcontext info`, `list`, `optimize`, `scaffold`, `script`, `migrations add`, `bundle`, `has-pending-model-changes`, `list`, `remove`, `script` | "By default, the project in the current directory" is both the target and the startup project; `--project` and `--startup-project` change that |

- Rails, Laravel and Django put the entry point inside the application, so the tool never has to find it. Mix
  takes the project file of the current directory.
- `dotnet ef` is the one tool that stands outside the application, and its documentation shows what that costs. It
  has two projects to locate. "The tools have to execute application code at design time", and they try three ways
  in turn to construct the context: a design-time factory, the application's service provider through
  `Program.CreateHostBuilder()`, a constructor without parameters. A design-time configuration that differs from
  the run-time one can "scaffold migrations for a model that differs from the model used by the application"
  [ef-cli] [ef-design].
- EF Core 11 adds a configuration file for the same problem: `.config/dotnet-ef.json`, with `project` and
  `startupProject` among its properties. "When `dotnet ef` runs, it walks up the directory tree from the current
  working directory and uses the first `.config/dotnet-ef.json` file it finds." [ef-cli].
- `dotnet ef` covers the schema only. It has no seed, reset, test or console command; seeding runs as a side
  effect of `database update` [ef-seeding].

## 10. What this says about the SQL tier page

One row per decision of [the page](../sql-tier.md), with the section of this note behind the verdict. "Supports"
means the precedents made the same choice, "contradicts" that they chose otherwise or warn against it, "split"
that they divide.

### Where the precedents contradict the page

1. **A database from the snapshot, and a baseline from the snapshot (2.3 item 4, 2.6).** The purpose is supported:
   Rails, Laravel and Ecto create a database from a dumped file, and Rails and Laravel squash with it. The format
   is contradicted. All three dump through the database's own tool into SQL, or in Rails into a Ruby file whose
   limit Rails states: it "cannot express everything your database may support such as triggers, sequences,
   stored procedures". The tier's migrations are hand-written SQL, so anything a script can create has to survive
   the round trip. A JSON description read by the generator is the `schema.rb` case; the precedent for a tier of
   raw SQL scripts is `structure.sql` (inferred from section 1). The snapshot can still serve the drift check.
2. **The tool "writes or updates the properties of a record in its source file" (2.3 item 2).** No source read
   updates a hand-edited file in place. EF Core documents two ways and says what each costs: scaffold once and
   maintain by hand with a way to detect changes, or scaffold repeatedly, which overwrites, and extend through
   partial classes. Django calls its counterpart "a shortcut, not definitive model generation". jOOQ and sqlc
   regenerate files nobody edits. The page rejects the partial-class form and proposes a third one without a
   precedent. "Write once, then let the drift check report" is the documented EF Core path (section 1).
3. **Queries described "as sqlc and sqlx's offline mode do" (2.3 item 3).** This is correct for sqlx and not for
   sqlc. sqlc by default parses the schema and the queries with its own engine and connects to nothing; preparing
   against a database is an optional analyzer, for PostgreSQL only, and a lint rule. The two tools stand for two
   designs, and sqlx's FAQ argues against the other one. On the page's open part the precedents are plain: sqlx,
   sqlc and Prisma TypedSQL describe only statements that are one fixed text, and each says so. None describes a
   statement composed at run time (section 7).
4. **Related rows: document JSON aggregation, build the multi-result batch, decide later on children by keys
   (2.5).** The order is the reverse of the two frameworks the page takes as its measure. Rails `includes` and
   Laravel `with` default to the third option, as do Django for to-many relations and Ecto. JSON aggregation in
   one statement is the default of the later SQL-first tools (jOOQ, Prisma, Drizzle), and Dapper is the precedent
   for the batch. So the precedents are split by generation, and the page sides with the SQL-first tools; what
   they contradict is treating children by keys as the option that can wait (section 3).
5. **A migrated template database per test run, a clone per test class and a rolled-back transaction per test
   (2.6).** The transaction per test is the default of all four frameworks that ship a fixture. The clone per
   class has no precedent in the sources read: the unit with its own database is the parallel worker, and Ecto
   runs concurrent tests inside one database. All four also ship a second mode for code that commits or tests
   transaction behaviour (truncation, or no wrapping), which the page does not list (section 4).
6. **No `down` migrations (2.6 and the non-goals of the page).** Every migration system read has a reverse path:
   Rails and Laravel document rolling back, Django reversing, EF Core generates `Down`, sqlx creates `.up.sql` and
   `.down.sql` pairs with `migrate add -r` [rails-migrations] [laravel-migrations] [django-migrations]
   [ef-managing] [sqlx-cli]. EF Core lists as a cost of migrating at start that "it's important to be able to roll
   back an applied migration in case of an issue" [ef-applying]. The one voice near the page's position is sqlc,
   which "ignores down migrations when parsing SQL files" [sqlc-ddl]. Rails itself limits the claim for data:
   "Data migrations can be hard to rollback safely and predictably." [rails-migrations].
7. **Seeds the application "ensures at every start" (2.6).** EF Core warns against exactly this when it is not
   under the migration lock: "The seeding code should not be part of the normal app execution as this can cause
   concurrency issues when multiple instances are running". Its own `UseSeeding` runs at every `Migrate` and is
   covered by the lock. Django puts required data into a versioned data migration that runs once. The page's
   separation of required data from development data is supported by Django and EF Core; running the former at
   every start is supported only in the locked form (section 5).
8. **SQLite as a first-class provider (open question 4).** Rails 8 and Laravel 11 make SQLite the default of a
   new application, and Rails calls its adapter "suitable for real production use". Django says about its own
   support that it "is not recommended that you run and migrate SQLite in a production environment unless you are
   very aware of the risks", and Rails keeps the sentence that "a busy production environment may overload
   SQLite". For the three things the page says must work there from the start, the precedents show the cost: no
   database-generated concurrency token (EF Core), so `[SqlVersion]` needs a column; a query check that needs the
   tool's own bytecode analysis (sqlx), hand-written types (Prisma) or does not exist (sqlc's analyzer); and
   schema changes by table rebuild (Django, EF Core), which bears on hand-written scripts and on the lint
   (sections 2, 6 and 7).

### Where the precedents are split

| Decision of the page | Verdict | What the precedents say |
|---|---|---|
| The script is the truth and `migration add` drafts it from the records (2.6, 5.2) | split | Rails, Laravel, Ecto, sqlx and sqlc keep the script hand-written. Django, EF Core, Prisma and Drizzle generate it, and every one of them makes the model the source of truth and puts indexes, constraints, lengths and defaults into it. Prisma and Drizzle are the precedent for a generated SQL file that is edited before it is applied. No tool read drafts from a model that deliberately lacks that detail; the generators that work without a model (Rails, Laravel, Phoenix) take the detail from the command line (section 1) |
| The draft leaves lengths, defaults and uniqueness to the developer (open question 1) | split | It matches Rails, where the generator writes only what the arguments say. It contradicts every diff-based generator, all of which read that detail from the model. A draft computed by comparing records with a snapshot also inherits the cost EF Core documents for that technique: a renamed property is drafted as drop and add (section 1) |
| Keys assigned in code are the main path, `[SqlGenerated]` with `RETURNING` the exception (2.1) | split | For UUID keys Laravel, Django, EF Core with Npgsql and Ecto generate in the application, and Laravel and Npgsql default to version 7; Rails uses a database default. The default key of all five frameworks is still an integer the database assigns and the framework reads back, and Dapper.Contrib treats both kinds as equals (`[Key]`, `[ExplicitKey]`) (section 2) |
| A partial update by key stays hand-written (2.1, open question 3) | split | It matches sqlc, sqlx and Dapper. Every framework ships a form for it: `update_columns`, `save(update_fields=…)`, the query builder's `update`, `ExecuteUpdate`, which EF Core recommends for a known change. The frameworks also document what such a form bypasses: callbacks and `updated_at` in Rails, events in Laravel, signals in Django, concurrency control in EF Core. On the tier the hand-written statement bypasses what 2.1 and 2.2 hang on the generated key statements, namely the version check, the timestamps and soft delete (inferred), and the page's survey found most updates to be of that kind (section 2) |
| No field-level auditing in the database; `IAuditScope.AddChange` by hand (2.2, 5.2) | split | Not building it before an application needs it contradicts nothing. As a mechanism the precedents say: every application-level audit hangs on a per-object hook of an ORM and misses set-based and raw statements, and the tier has only statements and no such hook. The two mechanisms that miss nothing are triggers and temporal tables. If field-level capture is needed later, the precedents point to the database and not to a generated call (section 8) |
| No named queries in `.sql` files, one way (5.2) | split | Inline SQL is the form of sqlx and Dapper. sqlc, HugSQL and Prisma TypedSQL require files and give separation and SQL tooling as reasons. sqlx, the closest relative of the tier, ships both forms under the same check, so "one way" is not what it chose (section 7) |
| Tenant scoping must enforce the same on both providers (2.2, 5.2) | split | No source read addresses tenant scoping. On the general rule the precedents go the other way: every tool ships features that one of its databases lacks and documents the gap at the feature; none requires parity (section 6) |
| One tool, `dotnet elarion`, "with one way to find the host project" (2.6, 5.2) | split | One command line for migrations, seeds, reset and tests is what Rails, Laravel, Django and Mix have, and `dotnet ef` has only the schema part. The four solve "finding the application" by putting the entry point into the application, and Rails resolves paths relative to that script, not to the working directory. A separate tool is the `dotnet ef` design, whose documentation shows the cost: two projects to name, application code run at design time, and in EF Core 11 a configuration file found by walking up from the working directory (section 9) |

### Where the precedents support the page

| Decision of the page | What the precedents say |
|---|---|
| `[SqlKey]` and generated statements whose only predicate is the key (2.1) | Dapper.Contrib (`Get`, `Insert`, `Update`, `Delete` by an attributed key) and jOOQ's `UpdatableRecord` do this over plain SQL. Separate insert, update and upsert calls avoid the insert-or-update guess that Django documents as a gotcha. Composite keys are supported by Ecto and Rails and not by Eloquent (section 2) |
| `UpsertAsync` (2.1) | Rails, Laravel, Django and Ecto ship it. Each can name the conflict target; Django requires it on PostgreSQL and SQLite, and Rails offers it on those two only (section 2) |
| `[SqlVersion]` in the predicate of update and delete (2.1) | Rails, EF Core, Ecto and jOOQ do this for updates; EF Core, Ecto and jOOQ also for deletes (for Rails the guide read speaks of updates only). All four raise by default; Ecto's `:stale_error_field` is the precedent for a conflict returned as a value (section 2) |
| `xmin` as the version on PostgreSQL (2.1) | The Npgsql provider documents it as "ideal for use as a concurrency token". It is the only source read that uses it (section 2) |
| Drift check as a build error (2.3 item 1) | EF Core has `migrations has-pending-model-changes` and since EF Core 9 fails `Migrate` on pending changes; Prisma detects drift through its shadow database; `cargo sqlx prepare --check` fails CI on stale query metadata (sections 1 and 7) |
| A code step in a migration must not read through current types (5.1) | Django ("you **need to use** these historical model versions") and EF Core ("Don't use the current `DbContext` or entity CLR types to move data in a migration") state the same rule (section 1) |
| `migration add <name>` writes the timestamped file (2.6) | Rails, Laravel, Ecto and sqlx do exactly this (section 1) |
| `db reset` and `db seed` (2.6) | `db:reset` and `db:seed`, `migrate:fresh --seed`, the `ecto.reset` alias. Rails notes that `db:reset` loads the schema file and does not replay migrations (sections 5 and 9) |
| A fixture the framework ships, against the real database (2.6) | Four frameworks ship one. EF Core, which does not, recommends tests "against their actual production database system" and calls its in-memory provider "highly discouraged" as a stand-in (section 4) |
| A module contributes its migrations (2.6) | Django keeps each application's migrations in that application, "distributed as part of, its codebase" [django-migrations]. Rails copies an engine's migrations into the host with a new timestamp [rails-migrations], which is a different model: the host owns the copies |
| No lazy loading, no relationship graph (section 3 of the page) | Ecto states the reason, and Rails, Laravel and Django each added a switch that forbids lazy loading (section 3) |
| SQL as text, no query-builder language (2.7, section 3 of the page) | sqlx, sqlc and Dapper hold the same position, sqlx in the same words: checked queries "without a DSL" (section 7) |
| Migrations applied at start on a few nodes (2.6) | EF Core calls it acceptable "for applications that prefer simple deployment" since the migration lock of EF Core 9, and lists the costs: elevated database permissions, no review of the SQL, no easy rollback (section 5) |

Not examined, so no verdict: the mapped types of 2.4, pagination and resource filters of 2.2, soft delete, the
lint for unsafe steps, and `SqlOrderBy`.

## 11. What could not be verified

- **Rails and UUID version 7.** The 8.1 guides, the 8.1 release notes and the Active Record changelog on
  `8-1-stable` do not mention it. Whether a later branch generates version 7 was not checked.
- **Rails and Laravel reading a record's fields from the schema at run time.** Rails says the attributes are "not
  in the model's code"; the mechanism was not read. For Eloquent nothing was read.
- **Laravel `DatabaseTransactions` and `LazilyRefreshDatabase`.** Neither is on the 13.x documentation pages read.
  Both files exist in the framework source; only `RefreshDatabase.php` (method names) and the start of
  `LazilyRefreshDatabase.php` were read.
- **Laravel and Django without optimistic locking.** The statement rests on the word not occurring on the pages
  named in section 2. A feature elsewhere in either framework is not excluded.
- **EF Core without an upsert.** None is on the pages read; no page says so.
- **PaperTrail, `audited` and `laravel-auditing` missing bulk statements.** Their documents state the hook and not
  the gap; the gap is inferred from the Rails and Laravel documentation. The `laravel-auditing` text was read in
  its documentation repository on `main`; its site names v13.0 as current.
- **A `SaveChanges` interceptor not seeing `ExecuteUpdate`.** Inferred from "completely unaware of EF's change
  tracker"; no sentence about interceptors was found.
- **Temporal tables.** SQL Server's were read only through the EF Core page. Whether PostgreSQL 19 has
  system-versioned tables was not checked, and MariaDB's were not read. Triggers on SQLite were not read.
- **`xmin` in practice.** Two updates of a row inside one transaction and transaction ID wrap-around were not
  examined; the PostgreSQL page only defines the column.
- **JSON aggregation on SQLite and its effect on types.** Not read. Laravel's page says SQLite 3.39 and later has
  JSON column support; nothing was read about aggregation functions or about dates and decimals inside JSON.
- **A drift check in Rails, Laravel or Ecto between a model and the database.** None was found; for Ecto no
  source read compares a schema module with the migrations.
- **Why sqlc, Dapper and jOOQ chose their form.** sqlc and Dapper give no reason on the pages read; jOOQ's
  reasons for database-first generation and for a DSL were not read beyond its code-generation page.
- **sqlc without generated key statements.** Inferred from its how-to pages, each of which shows a written query;
  no page states it as a rule.
- **Django's parallel test databases.** Only "Each process gets its own database" was read, not how they are
  created.
- **Prisma.** The pages describe Prisma ORM 7, where relation load strategies are marked Preview. The default
  documentation now describes Prisma ORM 8; of it only the relations page was read.
- **Ecto and Phoenix versions.** Read on `master` and `main`, which may be ahead of the released versions.
- **Drizzle.** The two pages state no version, and the SQL of a relational query was seen only in the page's
  example.
- **Costs of the model-first direction in Prisma and Drizzle.** Not found on the pages read, beyond the list of
  features the Prisma schema cannot represent.

## Sources

All accessed 2026-12-05.

[rails-migrations]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_migrations.md
[rails-querying]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_querying.md
[rails-callbacks]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_callbacks.md
[rails-testing]: https://github.com/rails/rails/blob/8-1-stable/guides/source/testing.md
[rails-cli]: https://github.com/rails/rails/blob/8-1-stable/guides/source/command_line.md
[rails-pg]: https://github.com/rails/rails/blob/8-1-stable/guides/source/active_record_postgresql.md
[rails-config]: https://github.com/rails/rails/blob/8-1-stable/guides/source/configuring.md
[rails-80]: https://github.com/rails/rails/blob/8-1-stable/guides/source/8_0_release_notes.md
[rails-71]: https://github.com/rails/rails/blob/8-1-stable/guides/source/7_1_release_notes.md
[rails-persistence]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/persistence.rb
[rails-relation]: https://github.com/rails/rails/blob/8-1-stable/activerecord/lib/active_record/relation.rb
[rails-bin]: https://github.com/rails/rails/blob/8-1-stable/railties/lib/rails/generators/rails/app/templates/bin/rails.tt
[rails-8-post]: https://rubyonrails.org/2024/11/7/rails-8-no-paas-required
[laravel-migrations]: https://github.com/laravel/docs/blob/13.x/migrations.md
[laravel-queries]: https://github.com/laravel/docs/blob/13.x/queries.md
[laravel-eloquent]: https://github.com/laravel/docs/blob/13.x/eloquent.md
[laravel-relationships]: https://github.com/laravel/docs/blob/13.x/eloquent-relationships.md
[laravel-dbtesting]: https://github.com/laravel/docs/blob/13.x/database-testing.md
[laravel-testing]: https://github.com/laravel/docs/blob/13.x/testing.md
[laravel-dusk]: https://github.com/laravel/docs/blob/13.x/dusk.md
[laravel-seeding]: https://github.com/laravel/docs/blob/13.x/seeding.md
[laravel-database]: https://github.com/laravel/docs/blob/13.x/database.md
[laravel-artisan]: https://github.com/laravel/docs/blob/13.x/artisan.md
[laravel-11]: https://github.com/laravel/docs/blob/11.x/releases.md
[laravel-refresh]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Foundation/Testing/RefreshDatabase.php
[laravel-lazyrefresh]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Foundation/Testing/LazilyRefreshDatabase.php
[django-migrations]: https://github.com/django/django/blob/stable/6.1.x/docs/topics/migrations.txt
[django-legacy]: https://github.com/django/django/blob/stable/6.1.x/docs/howto/legacy-databases.txt
[django-options]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/options.txt
[django-querysets]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/querysets.txt
[django-fields]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/fields.txt
[django-instances]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/models/instances.txt
[django-fetch]: https://github.com/django/django/blob/stable/6.1.x/docs/topics/db/fetch-modes.txt
[django-test-tools]: https://github.com/django/django/blob/stable/6.1.x/docs/topics/testing/tools.txt
[django-test-overview]: https://github.com/django/django/blob/stable/6.1.x/docs/topics/testing/overview.txt
[django-admin]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/django-admin.txt
[django-settings]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/settings.txt
[django-initial]: https://github.com/django/django/blob/stable/6.1.x/docs/howto/initial-data.txt
[django-databases]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/databases.txt
[django-postgres]: https://github.com/django/django/blob/stable/6.1.x/docs/ref/contrib/postgres/index.txt
[ef-schemas]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/index.md
[ef-managing]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/managing.md
[ef-teams]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/teams.md
[ef-applying]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/migrations/applying.md
[ef-scaffold]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/scaffolding/index.md
[ef-saving]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/index.md
[ef-execute]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/execute-insert-update-delete.md
[ef-concurrency]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/concurrency.md
[ef-generated]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/modeling/generated-properties.md
[ef-split]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/single-split-queries.md
[ef-related]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/related-data/index.md
[ef-lazy]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/related-data/lazy.md
[ef-test-strategy]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/testing/choosing-a-testing-strategy.md
[ef-test-db]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/testing/testing-with-the-database.md
[ef-seeding]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/modeling/data-seeding.md
[ef-seeding-sample]: https://github.com/dotnet/EntityFramework.Docs/blob/main/samples/core/Modeling/DataSeeding/DataSeedingContext.cs
[ef-sqlite]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/providers/sqlite/limitations.md
[ef-temporal]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/providers/sql-server/temporal-tables.md
[ef-interceptors]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/logging-events-diagnostics/interceptors.md
[ef-cli]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/cli/dotnet.md
[ef-design]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/cli/dbcontext-creation.md
[npgsql-concurrency]: https://www.npgsql.org/efcore/modeling/concurrency.html
[npgsql-generated]: https://www.npgsql.org/efcore/modeling/generated-properties.html
[ecto]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto.ex
[ecto-schema]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/schema.ex
[ecto-repo]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/repo.ex
[ecto-query]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/query.ex
[ecto-changeset]: https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/changeset.ex
[ecto-gen]: https://github.com/elixir-ecto/ecto_sql/blob/master/lib/mix/tasks/ecto.gen.migration.ex
[ecto-dump]: https://github.com/elixir-ecto/ecto_sql/blob/master/lib/mix/tasks/ecto.dump.ex
[ecto-load]: https://github.com/elixir-ecto/ecto_sql/blob/master/lib/mix/tasks/ecto.load.ex
[ecto-sandbox]: https://github.com/elixir-ecto/ecto_sql/blob/master/lib/ecto/adapters/sql/sandbox.ex
[phoenix-ecto-guide]: https://github.com/phoenixframework/phoenix/blob/main/guides/ecto.md
[phoenix-testing]: https://github.com/phoenixframework/phoenix/blob/main/guides/testing/testing_contexts.md
[phoenix-gen-schema]: https://github.com/phoenixframework/phoenix/blob/main/lib/mix/tasks/phx.gen.schema.ex
[phoenix-seeds]: https://github.com/phoenixframework/phoenix/blob/main/installer/templates/phx_ecto/seeds.exs.eex
[phoenix-mix]: https://github.com/phoenixframework/phoenix/blob/main/installer/templates/phx_single/mix.exs.eex
[mix]: https://github.com/elixir-lang/elixir/blob/main/lib/mix/lib/mix.ex
[sqlc-index]: https://github.com/sqlc-dev/sqlc/blob/main/docs/index.md
[sqlc-ddl]: https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/ddl.md
[sqlc-generate]: https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/generate.md
[sqlc-analyze]: https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/analyze.md
[sqlc-vet]: https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/vet.md
[sqlc-embed]: https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/embedding.md
[sqlc-update]: https://github.com/sqlc-dev/sqlc/blob/main/docs/howto/update.md
[sqlx-readme]: https://github.com/launchbadge/sqlx/blob/main/README.md
[sqlx-faq]: https://github.com/launchbadge/sqlx/blob/main/FAQ.md
[sqlx-cli]: https://github.com/launchbadge/sqlx/blob/main/sqlx-cli/README.md
[sqlx-macros]: https://github.com/launchbadge/sqlx/blob/main/src/macros/mod.rs
[dapper]: https://github.com/DapperLib/Dapper/blob/main/Readme.md
[dapper-contrib]: https://github.com/DapperLib/Dapper.Contrib/blob/main/Readme.md
[jooq-codegen]: https://www.jooq.org/doc/latest/manual/code-generation/
[jooq-crud]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/
[jooq-lock]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/optimistic-locking/
[jooq-multiset]: https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/multiset-value-constructor/
[prisma-mental]: https://www.prisma.io/docs/orm/v7/prisma-migrate/understanding-prisma-migrate/mental-model
[prisma-unsupported]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/unsupported-database-features
[prisma-seeding]: https://www.prisma.io/docs/orm/v7/prisma-migrate/workflows/seeding
[prisma-relations-v7]: https://www.prisma.io/docs/orm/v7/prisma-client/queries/relation-queries
[prisma-tx]: https://www.prisma.io/docs/orm/v7/prisma-client/queries/transactions
[prisma-typedsql]: https://www.prisma.io/docs/orm/v7/prisma-client/using-raw-sql/typedsql
[prisma-relations-8]: https://www.prisma.io/docs/orm/fundamentals/relations-and-joins
[drizzle-migrations]: https://orm.drizzle.team/docs/migrations
[drizzle-rqb]: https://orm.drizzle.team/docs/rqb-v2
[hugsql]: https://www.hugsql.org/
[papertrail]: https://github.com/paper-trail-gem/paper_trail/blob/master/README.md
[audited]: https://github.com/collectiveidea/audited/blob/main/README.md
[laravel-auditing]: https://github.com/owen-it/laravel-auditing-doc/blob/main/general-configuration.md
[simple-history]: https://github.com/django-commons/django-simple-history/blob/master/docs/common_issues.rst
[pg-triggers]: https://www.postgresql.org/docs/current/trigger-definition.html
[pg-plpgsql-trigger]: https://www.postgresql.org/docs/current/plpgsql-trigger.html
[pg-system-columns]: https://www.postgresql.org/docs/current/ddl-system-columns.html
