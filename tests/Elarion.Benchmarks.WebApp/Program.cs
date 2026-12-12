using Elarion.Benchmarks.WebApp;

// The benchmark's idiomatic application on its own, for an external load generator (oha, bombardier, wrk, k6):
//
//   dotnet run --project tests/Elarion.Benchmarks.WebApp -c Release -- --urls http://127.0.0.1:5080
//
// It prints a bearer token to send as `Authorization: Bearer <token>`. Every operation is POST /rpc/{operation} with the
// request as JSON (queries also answer QUERY), for example:
//
//   oha -z 10s -c 64 -m POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
//     -d '{"name":"Lamp","price":19.90,"stock":5}' http://127.0.0.1:5080/rpc/products.create
//
// The in-process benchmarks and the load runner are in tests/Elarion.Benchmarks (Web/).
var urls = args.SkipWhile(static arg => arg != "--urls").Skip(1).FirstOrDefault() ?? "http://127.0.0.1:5080";
var app = CatalogHost.Build(new BenchmarkHostOptions { Urls = urls, Args = args });
await app.StartAsync();
Console.WriteLine($"Listening on {string.Join(", ", app.Urls)}");
Console.WriteLine($"Bearer token: {BenchmarkInfrastructure.CreateToken()}");
await app.WaitForShutdownAsync();
