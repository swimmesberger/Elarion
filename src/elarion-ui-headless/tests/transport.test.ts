import {describe, expect, it} from "vitest"
import {httpBaseUrl} from "../src/index.js"

describe("httpBaseUrl", () => {
  it.each([
    [{rpcUrl: "/rpc"}, ""],
    [{rpcUrl: "https://api.example.com/rpc"}, "https://api.example.com"],
    [{rpcUrl: "https://example.com/billing/rpc/"}, "https://example.com/billing"],
    [{rpcUrl: "https://api.example.com/operations"}, "https://api.example.com"],
    [{rpcUrl: "/api/operations"}, ""],
    [{rpcUrl: "/api/operations", httpUrl: "/api"}, "/api"],
  ])("of %o is %s", (transport, expected) => expect(httpBaseUrl(transport)).toBe(expected))
})
