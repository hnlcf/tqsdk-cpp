import { describe, expect, it } from "vitest";
import { endpointHost, normalizeApiBase } from "./connection";

describe("node endpoint normalization", () => {
  it("accepts host:port shorthand and strips a trailing slash", () => {
    expect(normalizeApiBase("192.168.1.20:18081/")).toBe("http://192.168.1.20:18081");
    expect(normalizeApiBase(" http://node.example.com:18081/ ")).toBe(
      "http://node.example.com:18081",
    );
  });

  it("keeps a reverse-proxy path", () => {
    expect(normalizeApiBase("https://example.com/tq/")).toBe("https://example.com/tq");
  });

  it("rejects non-http schemes and embedded credentials", () => {
    expect(normalizeApiBase("file:///tmp/node")).toBeNull();
    expect(normalizeApiBase("http://user:pass@host:18081")).toBeNull();
    expect(normalizeApiBase("")).toBeNull();
  });

  it("formats the host shown in the topbar", () => {
    expect(endpointHost("http://10.0.0.8:18081")).toBe("10.0.0.8:18081");
    expect(endpointHost("/api")).toBe("/api");
  });
});
