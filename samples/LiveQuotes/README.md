# LiveQuotes — the Elarion realtime middle ground

A simulated market-data feed (~100 ticks/second) streamed through **in-memory actors**,
conflated to human-readable rates, and pushed to browsers over **SSE client events** — with **zero
database, zero broker, zero external infrastructure**. `dotnet run`, open the page, watch it tick.

This sample exists to make a positioning statement concrete. There is a class of realtime use cases —
live device/machine data, market-style feeds, presence, progress — that sits *between* "just poll a
table" and "operate Kafka": too hot for a database write per update, nowhere near needing
big-company delivery guarantees. Teams of five reinvent this middle ground badly (background threads,
lock-guarded dictionaries, hand-rolled WebSocket hubs). Elarion's answer is the composition you see
here, and every piece is a framework primitive doing what it was built for:

```
MarketFeedService (BackgroundService, this node's subscription to the vendor)
        │  in-process typed facade calls — deliberately NOT integration events
        ▼
StockQuoteActor per symbol   [Actor], keyed by symbol
        │  mailbox = first-come-first-served serialization, no locks
        │  sequence guard = the feed's order survives multi-channel delivery
        │  conflation = at most one push per 250 ms per symbol, latest value wins
        ▼
IClientEventPublisher        topic market.quoteChanged, resource-scoped per symbol
        ▼
GET /events (SSE)            browsers subscribe to exactly the symbols they display
GET /quotes, /quotes/{symbol}  the pull path: symbol discovery + ad-hoc queries
```

## Run it

```bash
dotnet run --project samples/LiveQuotes/LiveQuotes.Api
# → http://localhost:5210
```

## What to look at

- **`StockQuoteActor`** — hot values that may be lost, one of the two uses of an actor: plain fields, no locks,
  nothing stored (restart loss is the contract; the feed re-primes in one tick interval), the
  conflation window that bounds push volume no matter how hot the feed runs, and the
  `IClientEventInterest` pull check — a symbol nobody watches keeps its value current but never
  touches the wire.
- **`MarketSubscriptionObserver`** — the producer-side lifecycle (`[SubscriptionObserver<T>]` on the
  contract): every new subscriber is greeted with the symbol's current value through a per-subscriber
  sink, so the stream is self-converging — "last known value + everything since", reconnects included —
  and skipping unwatched publishes is safe.
- **`MarketFeedService`** and **`SimulatedVendor`** — the files a real system would change: replace the simulated vendor
  with the proprietary TCP/vendor client. The simulation keeps the property that matters: every subscriber gets the same
  ticks under the same numbers. Note what the feed does *not* do: publish integration events. The
  journal writes a row per event and one more per consumer — market ticks are neither durable nor business facts.
- **`GetQuote`/`ListQuotes`** — the pull path reads through the facade (mailbox-serialized with the
  feed). Queries and pushes carry the same `Quote` shape.
- **`/quotes/{symbol}/stream`** — the **ordered tier** (ADR-0052) next to the conflated hints: the actor
  also publishes every accepted tick into a `StreamHub<Quote>` (256-tick replay ring) and exposes it as a
  facade stream, mapped with `MapElarionStream`. `curl -N http://localhost:5210/quotes/ELN/stream` tails
  the full sequence; the SSE `id:` is the position in the stream, so a browser `EventSource` reconnect resumes
  gap-free within the ring (`Last-Event-ID`), and loss beyond it shows as a visible sequence jump. The position names
  the hub, so a reconnect at another node is greeted with that node's latest tick. The
  dashboard deliberately stays on client events — latest-wins is all a ticker needs.
- **`wwwroot/index.html`** — discover-then-stream: fetch `/quotes` once for the symbol list, open one
  `EventSource` with one subscription per symbol; the greeting converges every (re)connect, and a
  `seq` guard resolves greeting-vs-live-push ordering.
- **`LiveQuotes.Tests`** — the whole slice is clock-deterministic and Docker-free: conflation and the
  sequence guard are tested against a `FakeTimeProvider` through the *generated* actor registration.

## More than one node

Start a second one and compare:

```bash
dotnet run --project samples/LiveQuotes/LiveQuotes.Api -- --urls http://localhost:5211
```

Both show the same prices, changes and numbers, whenever each of them started. **Each node reads the feed**, has its own
actors and serves its own browsers. No node has to know of another one: put any load balancer in front, and there is no
database, no elected node and no routing rule.

That works because the vendor gives every subscriber the same. The question to ask of your own source is: **can each node
read it?**

- **Yes** (a multicast feed, a broker's fan-out, a table): this sample. The client events stay in the process, because every
  node publishes for its own subscribers, so do not set `Elarion:SeveralNodes` here. With it every topic of an application goes to
  all nodes, and each value would reach every browser once per node. An application that needs the setting for something else keeps the
  stream of this sample (`/quotes/{symbol}/stream`), which does not go through it, and drops the client event.
- **No, it allows one reader** (a licence for one connection, a serial line, one account): elect the reader with a role lease
  and let the values cross the database.
  [Live values on every node](https://elarion.wimmesberger.dev/docs/capabilities/events/streams#live-values-on-every-node)
  has the recipe and what it costs in time and disk.

And the honest ceiling, straight from the
[actors concept doc](https://elarion.wimmesberger.dev/docs/concepts/actors): if you need thousands of
ticks per second delivered to thousands of concurrent clients, you have left the classical web
application — that is dedicated market-data/streaming infrastructure territory, not a reason to grow
this sample.
