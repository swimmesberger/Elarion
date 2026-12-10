---
type: Research note
title: "Tenant scoping, authorization defaults, module hooks and declared errors: what other frameworks chose"
description: "How Rails, Laravel, Django, EF Core, PostgreSQL row-level security, Spring, ASP.NET Core, ABP, NestJS, Orchard Core, Odoo, Elixir and the typed RPC stacks answer six questions that the next-generation concept and the SQL-tier page answered from a survey of applications; says per decision whether the precedents support it, contradict it or are split."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T21:20:00Z }
status: draft
sources:
  - https://github.com/ErwinM/acts_as_tenant/blob/master/README.md
  - https://github.com/basecamp/activerecord-tenanted/blob/main/README.md
  - https://github.com/basecamp/activerecord-tenanted/blob/main/GUIDE.md
  - https://github.com/rails/rails/blob/main/guides/source/active_record_querying.md
  - https://github.com/laravel/docs/blob/13.x/eloquent.md
  - https://tenancyforlaravel.com/docs/v3/single-database-tenancy
  - https://v4.tenancyforlaravel.com/postgres-rls
  - https://github.com/spatie/laravel-multitenancy/blob/main/docs/installation/using-a-single-database.md
  - https://github.com/django-tenants/django-tenants/blob/master/docs/index.rst
  - https://github.com/django-tenants/django-tenants/blob/master/docs/use.rst
  - https://github.com/citusdata/django-multitenant/blob/main/README.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/filters.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/miscellaneous/multitenancy.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/sql-queries.md
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/execute-insert-update-delete.md
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/architecture/multi-tenancy/index.md
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/infrastructure/data-filtering.md
  - https://www.postgresql.org/docs/current/ddl-rowsecurity.html
  - https://www.postgresql.org/docs/current/functions-admin.html
  - https://www.postgresql.org/docs/current/sql-set.html
  - https://www.pgbouncer.org/features.html
  - https://github.com/supabase/supabase/blob/master/apps/docs/content/guides/database/postgres/row-level-security.mdx
  - https://github.com/PostgREST/postgrest/blob/main/docs/references/transactions.rst
  - https://github.com/PostgREST/postgrest/blob/main/docs/references/auth.rst
  - https://github.com/PostgREST/postgrest/blob/main/docs/explanations/db_authz.rst
  - https://github.com/PostgREST/postgrest/blob/main/docs/references/connection_pool.rst
  - https://www.sqlite.org/omitted.html
  - https://www.sqlite.org/c3ref/set_authorizer.html
  - https://github.com/django/django/blob/main/docs/topics/auth/default.txt
  - https://github.com/django/django/blob/main/docs/ref/middleware.txt
  - https://github.com/django/django/blob/main/docs/ref/contrib/auth.txt
  - https://github.com/django/django/blob/main/django/conf/project_template/project_name/settings.py-tpl
  - https://github.com/encode/django-rest-framework/blob/main/docs/api-guide/permissions.md
  - https://github.com/varvet/pundit/blob/main/README.md
  - https://github.com/CanCanCommunity/cancancan/blob/develop/docs/changing_defaults.md
  - https://github.com/CanCanCommunity/cancancan/blob/develop/docs/define_check_abilities.md
  - https://github.com/CanCanCommunity/cancancan/blob/develop/README.md
  - https://github.com/rails/rails/blob/main/railties/lib/rails/generators/rails/authentication/templates/app/controllers/concerns/authentication.rb.tt
  - https://github.com/laravel/docs/blob/13.x/authorization.md
  - https://github.com/laravel/docs/blob/13.x/authentication.md
  - https://github.com/laravel/framework/blob/13.x/src/Illuminate/Auth/Access/Gate.php
  - https://github.com/spring-projects/spring-security/blob/main/docs/modules/ROOT/pages/servlet/authorization/authorize-http-requests.adoc
  - https://github.com/spring-projects/spring-security/blob/main/docs/modules/ROOT/pages/servlet/authorization/method-security.adoc
  - https://github.com/spring-projects/spring-security/blob/main/web/src/main/java/org/springframework/security/web/access/intercept/RequestMatcherDelegatingAuthorizationManager.java
  - https://github.com/spring-projects/spring-boot/blob/main/documentation/spring-boot-docs/src/docs/antora/modules/reference/pages/web/spring-security.adoc
  - https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/security/authorization/policies.md
  - https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/security/authorization/secure-data.md
  - https://github.com/dotnet/aspnetcore/blob/main/src/Security/Authorization/Core/src/AuthorizationOptions.cs
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/fundamentals/authorization/index.md
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/architecture/domain-driven-design/application-services.md
  - https://cloud.google.com/iam/docs/roles-overview
  - https://docs.aws.amazon.com/service-authorization/latest/reference/reference_policies_actions-resources-contextkeys.html
  - https://github.com/smithy-lang/smithy/blob/main/docs/source-2.0/aws/aws-iam.rst
  - https://github.com/laravel/docs/blob/13.x/providers.md
  - https://github.com/laravel/docs/blob/13.x/container.md
  - https://github.com/laravel/docs/blob/13.x/packages.md
  - https://github.com/rails/rails/blob/main/guides/source/engines.md
  - https://github.com/rails/rails/blob/main/railties/lib/rails/railtie.rb
  - https://github.com/rails/rails/blob/main/railties/lib/rails/initializable.rb
  - https://github.com/rails/rails/blob/main/guides/source/configuring.md
  - https://github.com/spring-projects/spring-framework/blob/main/framework-docs/modules/ROOT/pages/core/beans/classpath-scanning.adoc
  - https://github.com/spring-projects/spring-framework/blob/main/framework-docs/modules/ROOT/pages/core/beans/java/basic-concepts.adoc
  - https://github.com/spring-projects/spring-framework/blob/main/framework-docs/modules/ROOT/pages/core/beans/dependencies/factory-dependson.adoc
  - https://github.com/spring-projects/spring-boot/blob/main/documentation/spring-boot-docs/src/docs/antora/modules/reference/pages/features/developing-auto-configuration.adoc
  - https://github.com/spring-projects/spring-boot/blob/main/documentation/spring-boot-docs/src/docs/antora/modules/reference/pages/using/auto-configuration.adoc
  - https://github.com/spring-projects/spring-modulith/blob/main/src/docs/antora/modules/ROOT/pages/fundamentals.adoc
  - https://github.com/spring-projects/spring-modulith/blob/main/src/docs/antora/modules/ROOT/pages/verification.adoc
  - https://github.com/spring-projects/spring-modulith/blob/main/src/docs/antora/modules/ROOT/pages/runtime.adoc
  - https://github.com/nestjs/docs.nestjs.com/blob/master/content/modules.md
  - https://github.com/nestjs/docs.nestjs.com/blob/master/content/components.md
  - https://github.com/nestjs/docs.nestjs.com/blob/master/content/fundamentals/lifecycle-events.md
  - https://github.com/nestjs/docs.nestjs.com/blob/master/content/application/configuration.md
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/architecture/modularity/basics.md
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/fundamentals/dependency-injection.md
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/infrastructure/global-features.md
  - https://github.com/abpframework/abp/blob/dev/docs/en/framework/infrastructure/features.md
  - https://github.com/elixir-lang/elixir/blob/main/lib/mix/lib/mix/tasks/compile.app.ex
  - https://github.com/elixir-lang/elixir/blob/main/lib/elixir/lib/application.ex
  - https://github.com/phoenixframework/phoenix/blob/main/guides/directory_structure.md
  - https://github.com/django/django/blob/main/docs/howto/delete-app.txt
  - https://github.com/django/django/blob/main/docs/ref/applications.txt
  - https://github.com/odoo/documentation/blob/19.0/content/developer/reference/backend/module.rst
  - https://github.com/OrchardCMS/OrchardCore/blob/main/src/docs/reference/modules/Features/README.md
  - https://github.com/OrchardCMS/OrchardCore/blob/main/src/OrchardCore/OrchardCore.Abstractions/Modules/Manifest/FeatureAttribute.cs
  - https://github.com/smithy-lang/smithy/blob/main/docs/source-2.0/spec/service-types.rst
  - https://github.com/smithy-lang/smithy/blob/main/docs/source-2.0/guides/evolving-models.rst
  - https://github.com/grpc/grpc.io/blob/main/content/en/docs/guides/error.md
  - https://protobuf.dev/reference/protobuf/proto3-spec/
  - https://github.com/aip-dev/google.aip.dev/blob/master/aip/general/0193.md
  - https://connectrpc.com/docs/go/errors
  - https://github.com/trpc/trpc/blob/main/www/v11/docs/server/error-handling.md
  - https://github.com/trpc/trpc/blob/main/www/v11/docs/server/error-formatting.md
  - https://github.com/trpc/trpc/blob/main/www/v11/docs/client/vanilla/error-handling.md
  - https://github.com/OAI/OpenAPI-Specification/blob/main/versions/3.2.0.md
  - https://github.com/rust-lang/book/blob/main/src/ch09-02-recoverable-errors-with-result.md
  - https://github.com/rust-lang/reference/blob/master/src/attributes/type_system.md
  - https://github.com/rust-lang/rust/blob/master/library/std/src/io/error.rs
  - https://github.com/JetBrains/kotlin-web-site/blob/master/docs/topics/sealed-classes.md
  - https://github.com/JetBrains/kotlin-web-site/blob/master/docs/topics/exceptions.md
  - https://github.com/swiftlang/swift-evolution/blob/main/proposals/0413-typed-throws.md
  - https://github.com/Effect-TS/website/blob/main/apps/web/src/content/docs/v3/error-management/expected-errors.mdx
  - https://github.com/Effect-TS/website/blob/main/apps/web/src/content/docs/v3/error-management/two-error-types.mdx
  - https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/fundamentals/minimal-apis/responses.md
  - https://github.com/laravel/docs/blob/13.x/routing.md
  - https://github.com/laravel/horizon/blob/5.x/config/horizon.php
  - https://github.com/dotnet/aspnetcore/blob/main/src/Identity/Core/src/IdentityApiEndpointRouteBuilderExtensions.cs
---
# Tenant scoping, authorization defaults, module hooks and declared errors in other frameworks

Scope: [Next generation](../next-gen.md) and [The SQL tier as the main path](../sql-tier.md) answered several open
questions from a survey of applications built on the framework. What applications do today shows what is used; it
does not show that the model is good. This note checks the same questions against what established frameworks
chose and, where their documentation gives one, the reason. It is input for decisions 2, 3, 9 and 10 of the
concept, its open questions on declared errors and on the module's `ConfigureServices` hook, and the tenant-scoping
proposal of the SQL-tier page. It does not recommend; section 7 says where the precedents support the two pages,
where they contradict them and where they are split.

Method: primary sources only (first-party documentation, the project's own repository, a specification), all read
on 2026-12-05. Most pages were read as their source file in the project's repository, on the branch named in the
URL; where a page states a version, the note gives it. Each claim carries the key of its source; the keys resolve
to URLs at the bottom. Statements are paraphrased, not quoted; identifiers in code font are the sources' own. A
sentence marked *(inferred)* is a conclusion of this note and is not stated by a source. Section 8 lists what
could not be verified.

## 1. Tenant scoping: where it is enforced

Three mechanisms occur. A filter the data-access library adds to the queries it builds; a policy the database
applies to every statement; and a separate store per tenant (a schema or a database), where no row of another
tenant is reachable on the connection at all.

| System (version read) | Mechanism | Hand-written SQL | No tenant set |
|---|---|---|---|
| `acts_as_tenant` [aat] | Rails `default_scope` on each model | not scoped, and the README lists it: `find_by_sql`, `connection.execute`, `exec_query`, plus `unscoped`, the counter methods and `update_column(s)` | not scoped, unless `require_tenant` is set; the shown default is `false` |
| Rails `default_scope` (main) [rails-query] | a scope applied to queries on the model; `unscoped` removes it | the guide does not discuss it | not applicable |
| `activerecord-tenanted` [art] [art-guide] | one database per tenant, through Rails' horizontal sharding; SQLite is the only adapter the README calls fully supported | runs on the tenant's connection *(inferred; the guide does not discuss raw SQL)* | `ActiveRecord::Tenanted::NoTenantError` |
| Laravel global scopes (13.x) [laravel-eloquent] | a constraint added to every Eloquent query of a model; `withoutGlobalScope(s)` removes it | the page does not say | not applicable |
| `stancl/tenancy` 3.x, single database [stancl3] | `BelongsToTenant` trait, a global scope | not scoped; the page says the package can only scope Eloquent and tells the reader to be careful with `DB` facade calls | not scoped |
| `stancl/tenancy` 4.x, PostgreSQL RLS [stancl4] | generated policies; a second database user for the tenant context; the tenant in a session variable | scoped on a table that has a policy | the tenant connection is described as mostly unusable outside a tenant context |
| `spatie/laravel-multitenancy` 4 [spatie] | none for rows; the single-database page only sets up the `tenants` table and tenant-aware cache and queues | not applicable | not applicable |
| `django-tenants` [dt] [dt-use] | one PostgreSQL schema per tenant; `search_path` is set in the database wrapper's `_cursor()` on every database operation | unqualified names resolve in the tenant's schema *(inferred from where the path is set)* | a request whose host matches no tenant is answered with 404 |
| `django-multitenant` [dmt] | tenant filters added to ORM calls after `set_current_tenant` | the README does not say | the unscoped API is used |
| EF Core global query filters [ef-filters] [ef-mt] | a LINQ `Where` added whenever the entity type is queried; `IgnoreQueryFilters` removes it | the pages read do not say (section 8) | not stated |
| ABP (dev) [abp-mt] [abp-filter] | a data filter on entities that implement `IMultiTenant`; `IDataFilter.Disable<IMultiTenant>()` removes it | the pages read do not say | `TenantId` null means the host side |
| PostgreSQL row-level security (19) [pg-rls] | policies evaluated for every statement on the table | scoped; that is the point | no policy on an enabled table means no row is visible |

### What the application-level libraries say about their limit

- The two libraries that state it state it plainly: the filter covers what the ORM builds, and nothing else.
  `acts_as_tenant` lists raw SQL among what it neither scopes nor checks [aat]; `stancl/tenancy` says a low-level
  query cannot be scoped by a package that works on Eloquent [stancl3].
- Neither offers a check that finds such a statement. No source read describes a build-time or start-time
  diagnostic for hand-written SQL that lacks the tenant predicate.
- Every one of them has an explicit, named way to leave the scope: `ActsAsTenant.without_tenant`, `unscoped`,
  `withoutGlobalScopes`, `withoutTenancy()`, `IgnoreQueryFilters`, `IDataFilter.Disable<IMultiTenant>()`,
  `CurrentTenant.Change` [aat] [rails-query] [laravel-eloquent] [stancl3] [ef-filters] [abp-mt]. None uses a
  warning for a cross-tenant read; it is a call in the code.
- A missing tenant fails open in most of them. `acts_as_tenant` scopes nothing without a tenant unless
  `require_tenant` is switched on [aat]; `django-multitenant` falls back to the unscoped API [dmt];
  `stancl/tenancy` 3.x describes its models as not scoped at all without a current tenant, and names the central
  admin panel as the use [stancl3]. `activerecord-tenanted` is the exception and raises [art-guide].
- EF Core's documentation presents the filter as a guard against accidents: it keeps developers from writing code
  that reaches another customer's data by mistake [ef-mt]. The multi-tenancy page calls its content working
  practices, not best practices. The filters page warns about required navigations (a filtered-out principal
  removes its dependents from the result) and lists two limitations: a filter only on the root type of a
  hierarchy, and no cycle detection [ef-filters]. Neither page read mentions raw SQL.

### The database policy

- PostgreSQL: with row security enabled, every normal access must pass a policy; without a policy the table
  denies by default. Superusers and roles with `BYPASSRLS` always bypass it. The table's owner bypasses it too,
  unless `ALTER TABLE … FORCE ROW LEVEL SECURITY` is set. `TRUNCATE` and `REFERENCES` are not subject to it.
  Referential integrity checks always bypass it, and the manual warns about information leaking through them
  [pg-rls].
- Setting the tenant: `set_config(name, value, is_local)` with `is_local` true lasts for the current transaction
  only, and corresponds to `SET LOCAL` [pg-setconfig] [pg-set]. A plain `SET` lasts for the session.
- PostgREST is the worked example. Every request runs inside one transaction; the role is switched with
  `SET LOCAL ROLE`, and the request's claims and headers are transaction-scoped settings read with
  `current_setting` [postgrest-tx] [postgrest-auth]. Its connecting role, the authenticator, is meant to have very
  limited access of its own [postgrest-auth].
- Pooling: PgBouncer's feature table marks `SET`/`RESET` as never usable under transaction pooling [pgbouncer].
  So a tenant set with a session-level `SET` leaks to the next borrower of the server connection or is lost;
  the transaction-local form is the one that survives a pooler *(the consequence is inferred; the table states only
  the incompatibility)*. PostgREST supports transaction pooling with prepared statements switched off and advises
  against an external pooler for performance [postgrest-pool].
- Views: a view runs with its owner's privileges, so a view created by a superuser bypasses every policy;
  `security_invoker = true` (PostgreSQL 15) or a non-superuser owner without `BYPASSRLS` avoids that
  [postgrest-authz]. Supabase repeats the point and adds that a policy does not take back a grant: a table needs
  both [supabase-rls].
- Foreign keys: `stancl/tenancy` 4.x notes that `ON DELETE CASCADE` crosses the policy, so deleting a shared row
  in a tenant context deletes other tenants' dependent rows [stancl4].

### Which one enforces

- **Policy as the mechanism.** Supabase and PostgREST expose the database to clients through a generic API, so no
  application code stands between a caller and a table. Supabase tells the reader to enable row-level security on
  every table of an exposed schema, and describes it as protection that also holds when the data is reached
  through other tooling [supabase-rls].
- **Filter as the mechanism, policy as an option.** `acts_as_tenant` scopes in the application and offers a
  `tenant_change_hook`, whose documented example sets a session variable for row-level security [aat].
  `stancl/tenancy` 4.x offers generated policies and says of them that they are a way to move scoping out of
  application code, not a security boundary against code that runs in the tenant context; with its trait-based
  manager the models are scoped twice by default, once by Eloquent and once by the policy [stancl4].
- **Separate stores.** `django-tenants` chose a schema per tenant and gives its reason: barely any change to
  application code [dt]. `activerecord-tenanted`, published under the `basecamp` organisation, chose a database
  per tenant, states isolation of data at rest as a principle, and fully supports only SQLite [art].
- EF Core documents a column with a filter and a database per tenant, and marks a schema per tenant as not
  supported and not recommended [ef-mt].

### SQLite

SQLite has no access control inside the database: `GRANT` and `REVOKE` are not implemented, because the only
permissions that apply are those of the file [sqlite-omitted]. Row-level policies are therefore not available
*(inferred; the page lists what is omitted and does not name policies)*. The authorizer callback runs while a
statement is compiled and can deny an action or a column; it is meant for SQL from an untrusted source and does
not filter rows [sqlite-auth]. The one precedent read that targets SQLite, `activerecord-tenanted`, isolates by
file [art].

## 2. Authorization defaults and derived permissions

### (a) Is a permission name derived by convention, and how fine is it

| System | Derived from | Granularity | Enforced without a declaration |
|---|---|---|---|
| Django (main) [django-auth] | each model: `app_label.{add,change,delete,view}_model`, created by `migrate` | four verbs per resource | no; a view names the permission with `permission_required` |
| Django REST framework [drf] | `DjangoModelPermissions` maps the HTTP method to the model permission: `POST` add, `PUT`/`PATCH` change, `DELETE` delete | three verbs enforced; `GET` needs no model permission unless `perms_map` is overridden | only when the class is set on the view or as the default |
| CanCanCan [cancan-abilities] [cancan-readme] | controller action and model; aliases `read` (index, show), `create`, `update`, `destroy`; `manage` means any action | four verbs per resource, plus custom actions | only with `load_and_authorize_resource` or `authorize!` |
| Laravel policies (13.x) [laravel-authz] | a policy class found by naming convention (`User` and `UserPolicy`); generated methods `viewAny`, `view`, `create`, `update`, `delete`, `restore`, `forceDelete` | seven verbs per resource | no; the controller or route calls it |
| Pundit [pundit] | a policy class per model, a query method per action | per action | no |
| ABP (dev) [abp-authz] [abp-appsvc] | nothing; a permission is declared in a `PermissionDefinitionProvider` and named on `[Authorize]` or on the CRUD service's `GetPolicyName`, `CreatePolicyName`, … | whatever is declared | no |
| Google Cloud IAM [gcp-iam] | `service.resource.verb`; usually one permission per REST method | per operation | yes, by the platform |
| AWS IAM [aws-sar] [smithy-iam] | actions are listed against API operations; some operations authorize several actions and some actions match no operation; Smithy carries the action on the operation as `aws.iam#iamAction` | per operation | yes, by the platform |

- A name derived from the resource by convention is common: Django, CanCanCan and Laravel all have it.
- None of the application frameworks read uses two verbs. The smallest set is four (Django, CanCanCan). The two
  cloud platforms go to one permission per operation.
- In every application framework read the derived name exists and is checked only where the code asks for it.
  Enforcing a derived permission on every operation without a declaration occurs only on the two cloud platforms.
- A permission nobody holds refuses: CanCanCan starts from no permissions at all [cancan-abilities]; ABP throws
  when an undefined permission is checked and refuses a disabled one [abp-authz]; Laravel resolves an ability that
  has neither policy nor gate to an empty callback [laravel-gate], which denies *(inferred from the source; the
  documentation page does not state it)*.
- Each has a one-line grant of everything: Django's `is_superuser` [django-contrib-auth], Laravel's `Gate::before`
  [laravel-authz], CanCanCan's `can :manage, :all` [cancan-abilities].

### (b) What a fresh application allows

| System | Nothing configured | What the documentation says about it |
|---|---|---|
| Spring Security (main) [spring-http] [spring-boot-sec] [spring-rmdam] | every request must be authenticated; Spring Boot secures the whole application, the error endpoint included, and prints a generated password | a rule set that ends in `denyAll` is called a healthy practice because it turns the rules into an allow list; a request that matches no rule is denied in the source |
| Spring method security [spring-method] | not activated by the Boot starter; when on, a method without an annotation is not secured | the page tells the reader to add a catch-all request rule for that reason |
| ASP.NET Core [aspnet-policies] [aspnet-secure] [aspnet-authopts] | open: the fallback policy is `null`; the default policy, used by a bare `[Authorize]`, requires an authenticated user | setting the fallback policy to require authentication is described as more secure than relying on each new controller to carry `[Authorize]`, and as the preferred way |
| Django (main) [django-auth] [django-mw] [django-tpl] | open: a view without a decorator serves everyone | `LoginRequiredMiddleware` makes every view require a login, with `login_not_required` as the opt-out; it is not in the project template's `MIDDLEWARE` |
| Django REST framework [drf] | open: `DEFAULT_PERMISSION_CLASSES` defaults to `AllowAny` | stated as the default, without a reason |
| Rails (main) [rails-authgen] | no authorization in the framework; the built-in authentication generator writes a concern with `before_action :require_authentication` and `allow_unauthenticated_access` as the opt-out | none read |
| Pundit [pundit] | open; `verify_authorized` in an `after_action` raises when an action did not call `authorize` | the README says the check is an aid during development and not a failsafe or an authorization mechanism |
| CanCanCan [cancan-defaults] | open; `check_authorization` raises `AuthorizationNotPerformed` after an action that did not authorize, `skip_authorization_check` opts out | offered for being certain that authorization is not forgotten |
| Laravel (13.x) [laravel-authn] [laravel-authz] | open: a route is protected by attaching the `auth` middleware; gates and policies return `false` for a guest | none read |
| ABP (dev) [abp-authz] | follows ASP.NET Core: `[Authorize]` per service or method | none read |

- Open is the majority default. Spring is the one framework read that refuses an unauthenticated request in a
  fresh application.
- The documentation of the others moves the same way: ASP.NET Core recommends the fallback policy, Django added a
  middleware that inverts its default, Rails' generator writes authentication as a filter on every controller.
- The two Ruby libraries can fail a request that forgot to authorize, as an opt-in hook that runs after the
  action. Pundit's README warns against treating it as protection [pundit].
- No source read describes a framework that refuses to start because no authorization was configured.

## 3. Module and package service registration

| System | Services found by | Imperative hook per module | Order between modules | Module dependencies |
|---|---|---|---|---|
| Laravel (13.x) [laravel-providers] [laravel-container] [laravel-packages] | the container builds a concrete class without any binding; a package's provider is found through `composer.json` | `register` and `boot` on a service provider | two phases: `register` may only bind, `boot` runs after every provider has registered | none between providers |
| Rails (main) [rails-engines] [rails-railtie] [rails-init] [rails-config] | an engine in the `Gemfile` is loaded at boot | `initializer` blocks on a railtie or engine | `before:` and `after:` on an initializer, sorted topologically; `config.railties_order` for whole railties | declared per initializer |
| Spring Framework (main) [spring-scan] [spring-bean] [spring-dependson] | classpath scanning for `@Component` | `@Bean` methods on a `@Configuration` class | bean creation follows injection; `@DependsOn` for a dependency that is not an injection | derived from injection, declared for the rest |
| Spring Boot (main) [spring-boot-autoconf] | an imports file in the jar; never component scanning | the auto-configuration class | `before`/`after` on `@AutoConfiguration`; affects only the order of definitions, creation still follows dependencies | declared where order matters |
| Spring Modulith (main) [modulith-fund] [modulith-verify] [modulith-runtime] | a module is each direct sub-package of the main package | `ApplicationModuleInitializer` beans | follows the module dependency structure | derived from the code; `allowedDependencies` is an optional declared list that verification enforces |
| NestJS [nest-modules] [nest-providers] [nest-lifecycle] | nothing: a provider is listed in its module's `providers` | the `@Module` metadata, and `forRoot()` on a dynamic module | hooks run by distance from the root in the import graph, deepest first | declared in `imports`; what is visible is declared in `exports` |
| ABP (dev) [abp-modules] [abp-di] | scanning of the module's assembly | `ConfigureServices`, with `PreConfigureServices` and `PostConfigureServices` | initialization in dependency order; the pre and post phases run before and after every module's main phase | `[DependsOn]`, which a module must declare |
| Elixir and Phoenix [mix-app] [elixir-app] [phoenix-dirs] | not applicable | the application's `start/2` callback and its list of children | children start in the listed order; an application starts after the applications it depends on | inferred from the project's dependencies by default; `extra_applications` for the rest |
| Orchard Core (main) [orchard-attr] | not read | not read | not read | `Dependencies` declared on the feature |
| Odoo (19.0) [odoo-manifest] | not applicable | install and uninstall hooks named in the manifest | dependencies are loaded first | `depends` declared in the manifest |

- **The hook survives discovery everywhere.** Laravel, Spring and ABP each discover ordinary services and each
  keep an imperative place per module.
- **What the hook is for.** ABP names it: custom factory methods and singleton instances, and configuring other
  modules [abp-di] [abp-modules]. Spring's `@Bean` is the method that instantiates and configures an object
  [spring-bean]. Laravel's provider is described as the place where an application is bootstrapped: bindings,
  listeners, middleware, routes [laravel-providers]. Rails' railtie exists for initializers, framework
  configuration, new `config` keys and subscribers [rails-railtie].
- **Order is handled in one of three ways.** Two phases, so that a registration never depends on another module's
  registration (Laravel says a provider that does more than bind in `register` may use a service that is not
  loaded yet [laravel-providers]; ABP's pre and post phases serve the same purpose [abp-modules]). Declared
  relations (`before:`/`after:`, `@AutoConfigureAfter`, `[DependsOn]`, `depends`). Or derived order (Spring bean
  creation, Spring Modulith's initializers, Mix's applications).
- **Dependencies are declared by hand in most module systems** that have a module concept: ABP, NestJS, Orchard
  Core, Odoo. Two derive them: Spring Modulith from references in the code, Mix from the dependency list of the
  project. NestJS gives its reason for the hand-kept list when it advises against global modules: `imports` makes
  a module's API available to others in a controlled and explicit way [nest-modules].
- **Spring Modulith keeps a declared list beside the derived graph**, as a constraint and not as a second source:
  a module may opt into naming its allowed dependencies, and verification then rejects any other. Verification
  also rejects cycles between modules and references into a module's internal packages [modulith-fund]
  [modulith-verify].
- ABP has the counterpart of a module spread over assemblies, `AdditionalAssembly`, and warns that needing it may
  point to a design mistake: an assembly would normally have a module class of its own [abp-modules].

## 4. Switching a module off

| System | The switch | Who decides | What the documentation says about consistency |
|---|---|---|---|
| Orchard Core (main) [orchard-features] [orchard-attr] | features enabled and disabled at run time, per tenant | an administrator; the module's author marks a feature `IsAlwaysEnabled`, `EnabledByDependencyOnly` or `DefaultTenantOnly` | enabling a feature enables what it depends on; disabling it disables the enabled features that depend on it |
| Odoo (19.0) [odoo-manifest] | modules are installed and uninstalled | an administrator; the author sets `installable` and `auto_install` | installing a module installs its dependencies first; `uninstall_hook` exists |
| ABP global features (dev) [abp-global] | a feature of a reusable module switched off | the developer of the final application | done at development time, because services are removed from the application model and tables are not created, which the page says is not possible at run time; `[RequiresGlobalFeature]` answers `404` |
| ABP features (dev) [abp-features] | a value per tenant, or by another condition, at run time | the host or the tenant | a different system; the global-features page sends the reader here for a per-tenant switch |
| Spring Boot (main) [spring-boot-using] [spring-boot-autoconf] | `spring.autoconfigure.exclude`, and `@ConditionalOnProperty` inside an auto-configuration | the deployment, where the author provided a condition | conditions on beans are evaluated in definition order, hence the advice to use them on auto-configuration classes only |
| NestJS [nest-config] | `ConditionalModule.registerWhen(Module, 'ENV_VAR')` | the host, per module it wraps | none; a module is loaded unless the variable is `false` |
| Laravel (13.x) [laravel-packages] | `dont-discover` in the application's `composer.json` | the host, at development time | none |
| Django (main) [django-delete] [django-apps] | the `INSTALLED_APPS` setting | the project | removal is an eight-step procedure: remove references and foreign keys, remove the models, create and apply the migration that drops the tables, squash references in other apps' migrations, deploy, and only then remove the entry |
| Rails (main) [rails-engines] | none in the framework; an engine loads when its gem is in the `Gemfile`, its routes exist where the host mounts it, its migrations are copied into the host | the host, in code | none read |

- **A switch per module that an administrator operates exists in the two systems built around installable
  modules**, Orchard Core and Odoo. Both declare dependencies by hand. Neither refuses to start over a missing
  dependency: Orchard Core cascades the change in both directions, and Odoo installs a module's dependencies
  with it.
- **In Orchard Core the module's author says what cannot be switched off** [orchard-attr].
- **The general-purpose frameworks switch at composition time.** NestJS, Laravel, Spring Boot and Rails let the
  host leave a module out; none of them documents what happens to that module's tables or to references from other
  modules.
- **The two statements about consistency agree.** ABP says tables and removed services cannot follow a run-time
  switch [abp-global]; Django's procedure ends with the configuration entry, after the schema and every reference
  are gone [django-delete].
- **Feature flag against module switch.** ABP draws the line: a global feature changes what exists (services,
  tables) and is decided at development time; a feature changes what a tenant may use and is decided at run time
  [abp-global] [abp-features].

## 5. Declared errors as part of an operation's contract

| System | Where the list lives | Checked by | Exhaustive for the caller |
|---|---|---|---|
| Smithy 2.0 [smithy-svc] [smithy-evolve] | `errors` on the operation, and `errors` on the service for those common to every operation | the model's validator; generators emit a type per error | not stated; adding an error is backward compatible only when it arises under conditions an existing client will not meet |
| gRPC [proto-spec] [grpc-errors] | nowhere per method: an `rpc` names a request and a response type only | nothing | a closed set of status codes; details travel as messages of the richer error model |
| Google AIP-193 [aip193] | not in the IDL; every error must carry `ErrorInfo` with a `reason` that is unique within a `domain` | not stated | no |
| Connect [connect-errors] | as gRPC: sixteen codes, optional typed details | nothing | no |
| tRPC v11 [trpc-fmt] [trpc-client-err] [trpc-server-err] | inferred: the global `errorFormatter`'s shape, and per procedure a union of shapes built by chaining `.errors()` | the TypeScript compiler, across client and server | the client's `safe()` returns the error as a value typed with that union |
| OpenAPI 3.2 [oas32] | `responses` per status code, written by hand or by a generator | nothing in the specification | no: the list is not expected to cover every code, only success and known errors; `default` covers the undeclared |
| ASP.NET Core minimal APIs [aspnet-results] | the handler's return type, `Results<T1, …, Tn>` | the C# compiler on the producing side: returning an undeclared type does not compile; the OpenAPI metadata follows from the type | not applicable (the caller is across HTTP) |
| Rust [rust-book] [rust-ref] [rust-io] | the signature, `Result<T, E>` | the compiler | yes for an ordinary enum *(inferred from the rule for the marked one)*; an enum marked `#[non_exhaustive]` forces a wildcard arm outside its crate, and the standard library's `io::ErrorKind` is marked so |
| Kotlin [kotlin-sealed] [kotlin-exc] | a sealed hierarchy as the return type; exceptions are all unchecked | the compiler | yes: `when` over a sealed type is checked for exhaustiveness |
| Swift 6.0 [se0413] | `throws(E)` in the signature, optional | the compiler | yes when typed |
| Effect 3 [effect-expected] [effect-two] | the error channel of `Effect<A, E, R>`, a union the compiler accumulates as effects are composed | the compiler | yes for expected errors; defects are not tracked in the type |

- **Two families.** The protobuf stacks do not declare errors per operation and rely on a closed set of codes with
  optional detail messages. Smithy, OpenAPI and the language-level designs put a list on the operation.
- **A list in the signature needs no hand-kept copy.** Effect infers the union [effect-expected]; tRPC infers it
  from the chained handlers [trpc-fmt]; ASP.NET Core derives the response metadata from `Results<…>`
  [aspnet-results]. OpenAPI's own text accepts that a hand-kept list is incomplete [oas32].
- **The stated cost is evolution, and it falls on the public boundary.** Swift's proposal is the most explicit:
  specifying the error type constrains how the implementation may change, errors are mostly propagated or shown
  and seldom handled exhaustively, and so "untyped `throws` is better for most scenarios" [se0413]. It limits
  typed throws to code inside one module or package, generic pass-through code, and constrained environments, and
  gives the example of a public function that later needs a second kind of error. Smithy treats a new error as
  compatible only under new conditions, and renaming one as breaking [smithy-evolve]. Rust provides
  `#[non_exhaustive]` so that a public enum can grow, and uses it on its own I/O error kinds [rust-ref] [rust-io].
- **Every typed design keeps a second, untyped channel.** Effect's defects [effect-two], Smithy's service-level
  common errors [smithy-svc], OpenAPI's `default` [oas32], tRPC's global formatter beneath the per-procedure
  handlers [trpc-fmt]. The declared list is the operation's own errors, never everything a call can return.
- **Where the type cannot express it, the documentation says so.** tRPC notes that TypeScript cannot describe
  what a function throws, so a caught error arrives untyped and has to be narrowed; `safe()` exists to return it
  as a value [trpc-client-err]. gRPC lists what the richer model costs: uneven support across languages, and
  proxies and loggers that cannot see the details [grpc-errors].

## 6. One prefix and one map call for a framework's endpoints

- **ASP.NET Core.** `MapIdentityApi<TUser>()` takes no prefix; its documentation comment tells the host to call
  `MapGroup` first to prefix all endpoints, and it returns a convention builder for the endpoints it added
  [aspnet-identity].
- **Rails.** The host mounts an engine at a path in its own routes file, `mount Blorgh::Engine, at: "/blog"`.
  Some engines ship a routing helper instead of `mount` [rails-engines].
- **Laravel.** A package loads its own routes from its provider's `boot` with `loadRoutesFrom`
  [laravel-packages]; the host does not map them. The prefix is then a configuration value of the package: Horizon
  reads its `path` from configuration [horizon-config]. Inside the host's own route files, `Route::prefix` groups
  routes [laravel-routing].

Two of the three place the package's routes with a call in the host's routing code. Laravel places them by
configuration.

## 7. What this says about the open questions

Per item: what the page proposes, then whether the precedents support it, contradict it or are split. Nothing
here is a recommendation.

### Next generation, decision 2: dependencies between modules are derived, not declared

**Split, with the majority against.** ABP, NestJS, Orchard Core and Odoo declare module dependencies by hand, and
ABP requires it. Spring Modulith derives them from the code and orders its initializers by the result, which is
the decision's design; Mix infers an application's dependencies from the project's; Spring orders bean creation by
injection.

One point contradicts the page's rejected alternative. The page rejects keeping a declared list beside the
derived one because two sources can disagree. Spring Modulith keeps exactly that, and uses the disagreement: the
declared list is an allow-list, and a derived dependency outside it fails verification. The precedent treats the
declared list as a constraint on the derived graph, not as an override of it.

Not covered by any precedent read: a dependency that exists without an injected contract (a registration that
relies on another module's registration). Laravel avoids the case by rule, ABP by phases and `[DependsOn]`
*(the comparison is inferred)*.

### Next generation, decision 3: every module is switchable, the host pins

**Split on the default, and one precedent contradicts who pins.**

- Switchable by default is what Orchard Core and Odoo do. In the general-purpose frameworks a module is switched
  only where the host wraps it (`ConditionalModule.registerWhen`, `dont-discover`, an exclude list). That is the
  other answer to the page's open question.
- The page rejects a kind chosen by the module's author. Orchard Core does that: the author marks a feature as
  always enabled. No precedent read lets the host pin.
- The page refuses to start when an enabled module depends on a disabled one. Orchard Core cascades instead: it
  enables the dependency, or disables the dependents. Odoo installs the dependencies.
- On the consistency of a disabled module the precedents say more than the page does. ABP states that tables and
  removed services cannot follow a run-time switch and therefore decides at development time; Django removes the
  configuration entry last, after the schema and all references. The concept does not say what a disabled module
  means for its migration steps, its tables or its rows.

### Next generation, decision 9: `{resource}.read` and `{resource}.write` derived from the operation

**The shape is supported, the granularity is contradicted, and the enforcement by default has no precedent in an
application framework.**

- Supported: deriving a permission name from the resource by convention (Django, CanCanCan, Laravel policies,
  Google Cloud IAM).
- Contradicted: two verbs. No system read stops at read and write. Django and CanCanCan use four, Laravel seven,
  the cloud platforms one per operation. Django REST framework's default mapping comes closest to a split by kind
  of request and still separates add, change and delete.
- No precedent: enforcing the derived permission on an operation that declared nothing. Every application
  framework read derives the name and leaves the check to the code. Only the cloud platforms enforce per
  operation by default, and their granularity is the operation.
- The open question's proposal (the host says in one line who holds permissions) has its counterpart in the
  one-line grants: `is_superuser`, `Gate::before`, `can :manage, :all`. Failing at start when the host says
  nothing has no precedent; Spring Boot's answer to the same situation is a generated credential and a warning.
- The claim that a guessed permission nobody holds fails closed matches CanCanCan, ABP and Laravel.

### Next generation, decision 10: a handler requires an authenticated caller unless it says otherwise

**Supported as the recommended posture; it is not the majority default.** Spring does it. ASP.NET Core's
documentation recommends it through the fallback policy and names `[AllowAnonymous]` as the opt-out, which is the
decision's design in the host framework Elarion runs on. Django's `LoginRequiredMiddleware` and Rails'
authentication generator have the same shape. Django without the middleware, Django REST framework, Laravel and
bare ASP.NET Core are open by default.

One caution from the precedents: Spring's method security leaves an unannotated method unsecured and its
documentation asks for a catch-all rule at the request level. A default that lives in one layer is documented
there as not enough when another entry point exists. The exemption of event consumers in decision 10 is such a
second entry point *(the application to Elarion is inferred)*.

### Next generation, open question: declared errors as a union type

**Supported for where the list lives; contradicted for the exhaustive caller.**

- Supported: a list carried by the type replaces a hand-kept annotation and lets the schema follow. Effect, tRPC's
  `.errors()` and ASP.NET Core's `Results<…>` all do this, the last one in C# with the OpenAPI metadata derived
  from the return type.
- Contradicted: the page names the caller's exhaustive `switch` as a gain. Swift's proposal, Smithy's
  compatibility rules and Rust's `#[non_exhaustive]` treat exhaustiveness across a published boundary as the
  cost: adding an error then breaks every caller. Swift recommends typed errors only inside one module or package.
  A generated client in another repository is a published boundary *(inferred)*.
- A constraint the precedents share: the typed list never covers everything. Each keeps an untyped channel for
  errors the operation's author did not declare. A union on a handler would cover the handler's own errors and not
  those of the pipeline around it *(inferred)*.

### Next generation, open question: whether `ConfigureServices` on a module survives

**Supported.** Every framework read that discovers services keeps an imperative hook per module. ABP's stated
uses for it are factory methods and singleton instances, which is the remainder the applications showed. For the
order between modules the precedents use two phases or declared relations; the concept's derived order
(decision 2) matches Spring Modulith's initializers.

### SQL tier: the tenant predicate in generated statements, a required scope fragment and a diagnostic

**No precedent for the diagnostic; the hole it addresses is the documented one.** Every application-level library
read scopes what its ORM builds and nothing else, and the two that speak about raw SQL say it is not scoped. None
checks hand-written statements. On a tier where every statement is hand-written, the proposal has to do more than
any library read does. That it sees a table spliced as a token and not one written as text is a limit none of the
precedents had to state, because none tries.

The open question on error against warning: every precedent read uses an explicit call to leave the scope and
none uses a warning.

A point the page does not address: what a statement does when no tenant is set. Most libraries read fail open
there; `activerecord-tenanted` and PostgreSQL's default-deny fail closed.

### SQL tier: row-level security is a recipe, not the enforcing mechanism

**Supported for a framework whose application code is the only client; the reason given is not the precedents'
reason.** `acts_as_tenant` and `stancl/tenancy` both keep the application filter and offer the policy as an
addition, and `stancl/tenancy` says outright that its policies are not a security boundary. The policy is the
enforcing mechanism only where clients reach tables through a generic API (Supabase, PostgREST).

The page's reason is that SQLite cannot enforce a policy. That is correct for SQLite. The precedents' answer on
SQLite is a different mechanism, not a weaker one.

What the recipe must say, from the sources: set the tenant per transaction (`set_config(…, true)` or
`SET LOCAL`), because a session-level `SET` does not work under transaction pooling; connect as a role that is
neither the tables' owner nor a superuser nor `BYPASSRLS`, or use `FORCE ROW LEVEL SECURITY`; treat views, foreign
key cascades and `TRUNCATE` as outside the policy; and note that the example in `acts_as_tenant`'s README uses the
session-level form.

### SQL tier: both providers enforce the same

**Contradicted by the one SQLite precedent.** The page weighs two mechanisms, a predicate and a policy, and
chooses the predicate because it works on both providers. It does not weigh the third. `activerecord-tenanted`
isolates tenants on SQLite by giving each a database file, fails closed without a tenant, and needs neither a
predicate nor a policy; `django-tenants` makes the same choice on PostgreSQL with schemas. On the provider where
the survey found the feature in use, the documented precedent is a store per tenant. Whether that fits one
migration plan and one connection string is not something the sources answer.

### Next generation, section 4: the prefix as the argument of the mapping call

**Supported, with one difference.** ASP.NET Core and Rails place a package's routes with a call in the host's
routing code, and the page's rejected alternative (the prefix as an option) is Laravel's way. `MapIdentityApi`
takes no prefix of its own and leaves it to `MapGroup`; the page offers both a prefix argument and a group.

## 8. What could not be verified from a primary source

- **EF Core and raw SQL.** The filters page, the multi-tenancy page, the SQL-queries page [ef-sql] and the
  `ExecuteUpdate`/`ExecuteDelete` page [ef-execute] were searched; none says whether a global query filter applies
  to `FromSql`, `SqlQuery` or `ExecuteSql`. The table leaves the cell open.
- **Laravel and raw queries.** The Eloquent page does not say that `DB::table` or `DB::select` skip global
  scopes; only `stancl/tenancy` says it.
- **ABP and raw SQL.** The two pages read do not discuss it.
- **`activerecord-tenanted` and the Rails team.** The repository is under the `basecamp` organisation and is not
  part of `rails/rails`. Who maintains it, and its relation to Rails core, was not read. Its guide contains
  unfinished sentences and a task list; it was treated as work in progress.
- **Spring Security, since which release.** That every request requires authentication by default, and that a
  request matching no rule is denied, were read in the current documentation and source. In which release either
  became the behavior was not verified.
- **Laravel, an ability that is not defined.** Read in `Gate.php` as resolving to an empty callback; that this
  denies is inferred, and the documentation page does not state it.
- **ABP's CRUD policy names.** The page says to set them; what a service does when one is left unset was not
  read.
- **PgBouncer and `SET LOCAL`.** The feature table lists `SET`/`RESET` only. That the transaction-local form works
  under transaction pooling is inferred from the definition of that mode.
- **SQLite and row-level policies.** Inferred from the absence of users and grants; no SQLite page read names the
  feature.
- **Orchard Core.** Only the features page and the `FeatureAttribute` source were read; how a module registers
  services and what a disabled feature does to its data were not.
- **Odoo.** Only the manifest reference was read; what uninstalling removes was not.
- **Phoenix.** Only the directory-structure guide was read; umbrella applications were not.
- **Kotlin's reason for unchecked exceptions** is not on the page read.
- **AWS.** That an IAM action usually carries the name of its API operation was not found as a sentence; the
  reference read says operations and actions are listed against each other and names the exceptions.
- **Reasons.** Django REST framework and Laravel state their defaults without giving a reason on the pages
  read. Where a table in section 2 or 4 says none read, no reason was found, which does not mean none exists.
- **Not examined:** Spring Security's reactive stack, Laravel Pennant, Rails feature-flag libraries, Kotlin's
  `Result` type and Java's checked exceptions.

## Sources

All accessed 2026-12-05.

[aat]: https://github.com/ErwinM/acts_as_tenant/blob/master/README.md
[art]: https://github.com/basecamp/activerecord-tenanted/blob/main/README.md
[art-guide]: https://github.com/basecamp/activerecord-tenanted/blob/main/GUIDE.md
[rails-query]: https://github.com/rails/rails/blob/main/guides/source/active_record_querying.md
[laravel-eloquent]: https://github.com/laravel/docs/blob/13.x/eloquent.md
[stancl3]: https://tenancyforlaravel.com/docs/v3/single-database-tenancy
[stancl4]: https://v4.tenancyforlaravel.com/postgres-rls
[spatie]: https://github.com/spatie/laravel-multitenancy/blob/main/docs/installation/using-a-single-database.md
[dt]: https://github.com/django-tenants/django-tenants/blob/master/docs/index.rst
[dt-use]: https://github.com/django-tenants/django-tenants/blob/master/docs/use.rst
[dmt]: https://github.com/citusdata/django-multitenant/blob/main/README.md
[ef-filters]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/filters.md
[ef-mt]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/miscellaneous/multitenancy.md
[ef-sql]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/querying/sql-queries.md
[ef-execute]: https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/execute-insert-update-delete.md
[abp-mt]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/architecture/multi-tenancy/index.md
[abp-filter]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/infrastructure/data-filtering.md
[pg-rls]: https://www.postgresql.org/docs/current/ddl-rowsecurity.html
[pg-setconfig]: https://www.postgresql.org/docs/current/functions-admin.html
[pg-set]: https://www.postgresql.org/docs/current/sql-set.html
[pgbouncer]: https://www.pgbouncer.org/features.html
[supabase-rls]: https://github.com/supabase/supabase/blob/master/apps/docs/content/guides/database/postgres/row-level-security.mdx
[postgrest-tx]: https://github.com/PostgREST/postgrest/blob/main/docs/references/transactions.rst
[postgrest-auth]: https://github.com/PostgREST/postgrest/blob/main/docs/references/auth.rst
[postgrest-authz]: https://github.com/PostgREST/postgrest/blob/main/docs/explanations/db_authz.rst
[postgrest-pool]: https://github.com/PostgREST/postgrest/blob/main/docs/references/connection_pool.rst
[sqlite-omitted]: https://www.sqlite.org/omitted.html
[sqlite-auth]: https://www.sqlite.org/c3ref/set_authorizer.html
[django-auth]: https://github.com/django/django/blob/main/docs/topics/auth/default.txt
[django-mw]: https://github.com/django/django/blob/main/docs/ref/middleware.txt
[django-contrib-auth]: https://github.com/django/django/blob/main/docs/ref/contrib/auth.txt
[django-tpl]: https://github.com/django/django/blob/main/django/conf/project_template/project_name/settings.py-tpl
[drf]: https://github.com/encode/django-rest-framework/blob/main/docs/api-guide/permissions.md
[pundit]: https://github.com/varvet/pundit/blob/main/README.md
[cancan-defaults]: https://github.com/CanCanCommunity/cancancan/blob/develop/docs/changing_defaults.md
[cancan-abilities]: https://github.com/CanCanCommunity/cancancan/blob/develop/docs/define_check_abilities.md
[cancan-readme]: https://github.com/CanCanCommunity/cancancan/blob/develop/README.md
[rails-authgen]: https://github.com/rails/rails/blob/main/railties/lib/rails/generators/rails/authentication/templates/app/controllers/concerns/authentication.rb.tt
[laravel-authz]: https://github.com/laravel/docs/blob/13.x/authorization.md
[laravel-authn]: https://github.com/laravel/docs/blob/13.x/authentication.md
[laravel-gate]: https://github.com/laravel/framework/blob/13.x/src/Illuminate/Auth/Access/Gate.php
[spring-http]: https://github.com/spring-projects/spring-security/blob/main/docs/modules/ROOT/pages/servlet/authorization/authorize-http-requests.adoc
[spring-method]: https://github.com/spring-projects/spring-security/blob/main/docs/modules/ROOT/pages/servlet/authorization/method-security.adoc
[spring-rmdam]: https://github.com/spring-projects/spring-security/blob/main/web/src/main/java/org/springframework/security/web/access/intercept/RequestMatcherDelegatingAuthorizationManager.java
[spring-boot-sec]: https://github.com/spring-projects/spring-boot/blob/main/documentation/spring-boot-docs/src/docs/antora/modules/reference/pages/web/spring-security.adoc
[aspnet-policies]: https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/security/authorization/policies.md
[aspnet-secure]: https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/security/authorization/secure-data.md
[aspnet-authopts]: https://github.com/dotnet/aspnetcore/blob/main/src/Security/Authorization/Core/src/AuthorizationOptions.cs
[abp-authz]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/fundamentals/authorization/index.md
[abp-appsvc]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/architecture/domain-driven-design/application-services.md
[gcp-iam]: https://cloud.google.com/iam/docs/roles-overview
[aws-sar]: https://docs.aws.amazon.com/service-authorization/latest/reference/reference_policies_actions-resources-contextkeys.html
[smithy-iam]: https://github.com/smithy-lang/smithy/blob/main/docs/source-2.0/aws/aws-iam.rst
[laravel-providers]: https://github.com/laravel/docs/blob/13.x/providers.md
[laravel-container]: https://github.com/laravel/docs/blob/13.x/container.md
[laravel-packages]: https://github.com/laravel/docs/blob/13.x/packages.md
[rails-engines]: https://github.com/rails/rails/blob/main/guides/source/engines.md
[rails-railtie]: https://github.com/rails/rails/blob/main/railties/lib/rails/railtie.rb
[rails-init]: https://github.com/rails/rails/blob/main/railties/lib/rails/initializable.rb
[rails-config]: https://github.com/rails/rails/blob/main/guides/source/configuring.md
[spring-scan]: https://github.com/spring-projects/spring-framework/blob/main/framework-docs/modules/ROOT/pages/core/beans/classpath-scanning.adoc
[spring-bean]: https://github.com/spring-projects/spring-framework/blob/main/framework-docs/modules/ROOT/pages/core/beans/java/basic-concepts.adoc
[spring-dependson]: https://github.com/spring-projects/spring-framework/blob/main/framework-docs/modules/ROOT/pages/core/beans/dependencies/factory-dependson.adoc
[spring-boot-autoconf]: https://github.com/spring-projects/spring-boot/blob/main/documentation/spring-boot-docs/src/docs/antora/modules/reference/pages/features/developing-auto-configuration.adoc
[spring-boot-using]: https://github.com/spring-projects/spring-boot/blob/main/documentation/spring-boot-docs/src/docs/antora/modules/reference/pages/using/auto-configuration.adoc
[modulith-fund]: https://github.com/spring-projects/spring-modulith/blob/main/src/docs/antora/modules/ROOT/pages/fundamentals.adoc
[modulith-verify]: https://github.com/spring-projects/spring-modulith/blob/main/src/docs/antora/modules/ROOT/pages/verification.adoc
[modulith-runtime]: https://github.com/spring-projects/spring-modulith/blob/main/src/docs/antora/modules/ROOT/pages/runtime.adoc
[nest-modules]: https://github.com/nestjs/docs.nestjs.com/blob/master/content/modules.md
[nest-providers]: https://github.com/nestjs/docs.nestjs.com/blob/master/content/components.md
[nest-lifecycle]: https://github.com/nestjs/docs.nestjs.com/blob/master/content/fundamentals/lifecycle-events.md
[nest-config]: https://github.com/nestjs/docs.nestjs.com/blob/master/content/application/configuration.md
[abp-modules]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/architecture/modularity/basics.md
[abp-di]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/fundamentals/dependency-injection.md
[abp-global]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/infrastructure/global-features.md
[abp-features]: https://github.com/abpframework/abp/blob/dev/docs/en/framework/infrastructure/features.md
[mix-app]: https://github.com/elixir-lang/elixir/blob/main/lib/mix/lib/mix/tasks/compile.app.ex
[elixir-app]: https://github.com/elixir-lang/elixir/blob/main/lib/elixir/lib/application.ex
[phoenix-dirs]: https://github.com/phoenixframework/phoenix/blob/main/guides/directory_structure.md
[django-delete]: https://github.com/django/django/blob/main/docs/howto/delete-app.txt
[django-apps]: https://github.com/django/django/blob/main/docs/ref/applications.txt
[odoo-manifest]: https://github.com/odoo/documentation/blob/19.0/content/developer/reference/backend/module.rst
[orchard-features]: https://github.com/OrchardCMS/OrchardCore/blob/main/src/docs/reference/modules/Features/README.md
[orchard-attr]: https://github.com/OrchardCMS/OrchardCore/blob/main/src/OrchardCore/OrchardCore.Abstractions/Modules/Manifest/FeatureAttribute.cs
[smithy-svc]: https://github.com/smithy-lang/smithy/blob/main/docs/source-2.0/spec/service-types.rst
[smithy-evolve]: https://github.com/smithy-lang/smithy/blob/main/docs/source-2.0/guides/evolving-models.rst
[grpc-errors]: https://github.com/grpc/grpc.io/blob/main/content/en/docs/guides/error.md
[proto-spec]: https://protobuf.dev/reference/protobuf/proto3-spec/
[aip193]: https://github.com/aip-dev/google.aip.dev/blob/master/aip/general/0193.md
[connect-errors]: https://connectrpc.com/docs/go/errors
[trpc-server-err]: https://github.com/trpc/trpc/blob/main/www/v11/docs/server/error-handling.md
[trpc-fmt]: https://github.com/trpc/trpc/blob/main/www/v11/docs/server/error-formatting.md
[trpc-client-err]: https://github.com/trpc/trpc/blob/main/www/v11/docs/client/vanilla/error-handling.md
[oas32]: https://github.com/OAI/OpenAPI-Specification/blob/main/versions/3.2.0.md
[rust-book]: https://github.com/rust-lang/book/blob/main/src/ch09-02-recoverable-errors-with-result.md
[rust-ref]: https://github.com/rust-lang/reference/blob/master/src/attributes/type_system.md
[rust-io]: https://github.com/rust-lang/rust/blob/master/library/std/src/io/error.rs
[kotlin-sealed]: https://github.com/JetBrains/kotlin-web-site/blob/master/docs/topics/sealed-classes.md
[kotlin-exc]: https://github.com/JetBrains/kotlin-web-site/blob/master/docs/topics/exceptions.md
[se0413]: https://github.com/swiftlang/swift-evolution/blob/main/proposals/0413-typed-throws.md
[effect-expected]: https://github.com/Effect-TS/website/blob/main/apps/web/src/content/docs/v3/error-management/expected-errors.mdx
[effect-two]: https://github.com/Effect-TS/website/blob/main/apps/web/src/content/docs/v3/error-management/two-error-types.mdx
[aspnet-results]: https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/fundamentals/minimal-apis/responses.md
[laravel-routing]: https://github.com/laravel/docs/blob/13.x/routing.md
[horizon-config]: https://github.com/laravel/horizon/blob/5.x/config/horizon.php
[aspnet-identity]: https://github.com/dotnet/aspnetcore/blob/main/src/Identity/Core/src/IdentityApiEndpointRouteBuilderExtensions.cs
