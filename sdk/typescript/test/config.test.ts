import { describe, expect, it } from "vitest";
import { cleanApiKey, isSendableApiKey, resolveConfig, spansUrl } from "../src/config.js";

describe("resolveConfig", () => {
  it("has working defaults", () => {
    const config = resolveConfig({}, {});
    expect(config).toMatchObject({
      apiKey: undefined,
      endpoint: "http://localhost:8080",
      enabled: true,
      sampleRate: 1,
      captureContent: true,
      privacy: true,
      flushIntervalMs: 2000,
      maxBatchSpans: 100,
      maxQueueSpans: 10_000,
      maxRetries: 5,
    });
    expect(spansUrl(config)).toBe("http://localhost:8080/v1/spans");
  });

  it("reads PULSE_* variables, and options win over them", () => {
    const env = {
      PULSE_API_KEY: " pk_env \n",
      PULSE_ENDPOINT: "https://pulse.example.com/",
      PULSE_ENABLED: "false",
      PULSE_SAMPLE_RATE: "0.25",
      PULSE_CAPTURE_CONTENT: "0",
      PULSE_PRIVACY: "off",
      PULSE_PRIVACY_KEY: "shield",
    };
    const config = resolveConfig({}, env);
    expect(config).toMatchObject({
      apiKey: "pk_env",
      endpoint: "https://pulse.example.com/",
      enabled: false,
      sampleRate: 0.25,
      captureContent: false,
      privacy: false,
      privacyKey: "shield",
    });
    expect(spansUrl(config)).toBe("https://pulse.example.com/v1/spans");
    expect(resolveConfig({ apiKey: "pk_option", sampleRate: 1, enabled: true }, env)).toMatchObject({
      apiKey: "pk_option",
      sampleRate: 1,
      enabled: true,
    });
  });

  it.each([
    [{ endpoint: "localhost:8080" }],
    [{ sampleRate: 1.5 }],
    [{ sampleRate: Number.NaN }],
    [{ flushIntervalMs: 0 }],
    [{ maxBatchSpans: 501 }],
    [{ maxBatchSpans: 100, maxQueueSpans: 10 }],
    [{ maxRetries: -1 }],
    [{ privacy: { detect: ["passport" as never] } }],
  ])("rejects %j", (options) => {
    expect(() => resolveConfig(options, {})).toThrow(RangeError);
  });

  it("rejects a sample rate that is not a number", () => {
    expect(() => resolveConfig({}, { PULSE_SAMPLE_RATE: "half" })).toThrow(RangeError);
  });
});

describe("API keys", () => {
  it("removes what copying and pasting leaves around a key", () => {
    expect(cleanApiKey("\u001b[200~pk_abc\u001b[201~\r\n")).toBe("pk_abc");
    expect(cleanApiKey("﻿pk_abc ")).toBe("pk_abc");
    expect(cleanApiKey("   ")).toBeUndefined();
    expect(cleanApiKey(undefined)).toBeUndefined();
  });

  it("trims long runs in linear time", () => {
    const started = performance.now();
    expect(cleanApiKey(`${"﻿".repeat(100_000)}pk_abc${"﻿".repeat(100_000)}`)).toBe("pk_abc");
    expect(spansUrl(resolveConfig({ endpoint: `https://pulse.example.com${"/".repeat(100_000)}` }, {}))).toBe(
      "https://pulse.example.com/v1/spans",
    );
    expect(performance.now() - started).toBeLessThan(1000);
  });

  it("sends only keys that fit in a header", () => {
    expect(isSendableApiKey("pk_abc")).toBe(true);
    expect(isSendableApiKey("pk abc")).toBe(false);
    expect(isSendableApiKey("pk_é")).toBe(false);
  });
});
