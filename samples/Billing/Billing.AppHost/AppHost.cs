// .NET Aspire orchestration for the Billing sample: provisions a PostgreSQL container and runs the API
// against it. `dotnet run --project samples/Billing/Billing.AppHost` brings up the database, injects its
// connection string into the API (resource name "billing"), and opens the Aspire dashboard with traces
// and metrics collected over OTLP. Requires a container runtime (Docker/Podman) and the Aspire CLI.

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithDataVolume();

var billingDb = postgres.AddDatabase("billing");

var api = builder.AddDotnetProject("api", "../Billing.Api/Billing.Api.csproj")
    .WithReference(billingDb)
    .WaitFor(billingDb);

// The Vite + React frontend. Aspire runs `npm run dev` and injects the API's https URL as VITE_API_URL, so the
// generated client calls the operations over HTTP/2 (trust the development certificate once with
// `dotnet dev-certs https --trust`). Run `npm ci` and `npm run build` at the repository root once beforehand: the web app
// is a member of the repository's npm workspace and links the framework's UI packages, which must be built.
builder.AddViteApp("web", "../Billing.Web")
    .WithReference(api)
    .WithEnvironment("VITE_API_URL", api.GetEndpoint("https"))
    .WaitFor(api);

builder.Build().Run();
