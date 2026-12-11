/**
 * `wrap(client)`: records every model call made through an LLM client object.
 *
 * The provider SDKs are never imported. A client is recognised by its shape (the
 * property path of its main method), and a transparent proxy intercepts only the
 * methods listed for that shape; everything else reaches the real client
 * untouched. The proxy never throws because of Pulse: if recording fails, the
 * call still runs and returns exactly what the provider SDK returned. Budget
 * Guard is the one deliberate exception: its `block` policy rejects the call
 * with `BudgetExceeded`, and `downgrade` sends it to a cheaper model.
 */

import { annotate, type Decision } from "./guard.js";
import { log } from "./log.js";
import type { Span } from "./span.js";
import type { Tracer } from "./tracer.js";

/** Collects the chunks of one streamed response. */
export interface Accumulator {
  add(chunk: unknown): void;
  finish(span: Span): void;
}

/** How to record one client method. */
export interface Operation {
  /** OpenTelemetry GenAI operation name: chat, embeddings, generate_content. */
  name: string;
  request(span: Span, params: Readonly<Record<string, unknown>>): void;
  response(span: Span, response: unknown): void;
  /** An accumulator when the call streams its response. */
  stream?(params: Readonly<Record<string, unknown>>): Accumulator | null;
}

/** A family of clients that share an API layout (an SDK and its compatible clones). */
export interface Shape {
  /** The provider name when the client's class does not say. */
  provider: string;
  detect: readonly string[];
  /** Operations by dotted path, such as "chat.completions.create". */
  routes: ReadonlyMap<string, Operation>;
  /** Methods that return a new client, which stays instrumented. */
  rewrap: ReadonlySet<string>;
}

interface Router {
  shape: Shape;
  prefixes: ReadonlySet<string>;
  provider: string;
  tracer: () => Tracer;
}

interface Call {
  tracer: Tracer;
  span: Span;
  operation: Operation;
  started: number;
}

const WRAPPED = Symbol("pulse-llm.wrapped");

type AnyFunction = (...args: unknown[]) => unknown;

const isObject = (value: unknown): value is object => (typeof value === "object" || typeof value === "function") && value !== null;

function isThenable(value: unknown): value is PromiseLike<unknown> {
  return isObject(value) && typeof (value as { then?: unknown }).then === "function";
}

/**
 * Whether `value` is a method to run against the real object rather than a class:
 * methods, arrow functions and generator methods, but not constructors, which
 * would lose their static members if bound.
 */
function isMethod(value: unknown): value is AnyFunction {
  if (typeof value !== "function") {
    return false;
  }

  const kind = (Object.getPrototypeOf(value) as { constructor?: { name?: string } } | null)?.constructor?.name;
  return !Object.hasOwn(value, "prototype") || kind === "GeneratorFunction" || kind === "AsyncGeneratorFunction";
}

function isAsyncIterable(value: unknown): value is AsyncIterable<unknown> {
  return isObject(value) && typeof (value as { [Symbol.asyncIterator]?: unknown })[Symbol.asyncIterator] === "function";
}

export function wrap<T>(client: T, tracer: () => Tracer, shapes: readonly Shape[], provider: string | undefined): T {
  if (!isObject(client)) {
    log.warn("wrap() expects a client object; it is returned unchanged");
    return client;
  }

  if ((client as { [WRAPPED]?: boolean })[WRAPPED] === true) {
    return client;
  }

  const shape = detect(client, shapes);
  if (shape === undefined) {
    log.warn(`wrap() does not recognise ${client.constructor?.name ?? "this client"}; it is returned unchanged`);
    return client;
  }

  const router: Router = {
    shape,
    prefixes: prefixesOf(shape),
    provider: (provider ?? providerOf(client, shape)).toLowerCase(),
    tracer,
  };
  return clientProxy(client, router, []) as T;
}

function detect(client: object, shapes: readonly Shape[]): Shape | undefined {
  for (const shape of shapes) {
    try {
      let target: unknown = client;
      for (const name of shape.detect) {
        target = isObject(target) ? (target as Record<string, unknown>)[name] : undefined;
      }

      if (typeof target === "function") {
        return shape;
      }
    } catch {
      // A property that throws simply means "not this shape".
    }
  }

  return undefined;
}

function prefixesOf(shape: Shape): Set<string> {
  const prefixes = new Set<string>();
  for (const route of shape.routes.keys()) {
    const parts = route.split(".");
    for (let length = 1; length < parts.length; length++) {
      prefixes.add(parts.slice(0, length).join("."));
    }
  }

  return prefixes;
}

function providerOf(client: object, shape: Shape): string {
  const name = (client.constructor?.name ?? "").toLowerCase();
  if (name === "openai" || name === "azureopenai") {
    return "openai";
  }

  if (name.startsWith("anthropic")) {
    return "anthropic"; // Anthropic, AnthropicBedrock, AnthropicVertex
  }

  if (name === "googlegenai") {
    return "google";
  }

  return name === "" || name === "object" ? shape.provider : name;
}

/** Looks and behaves like the wrapped object; only the routed methods are instrumented. */
function clientProxy(target: object, router: Router, path: readonly string[]): object {
  const bound = new Map<PropertyKey, { original: unknown; replacement: unknown }>();
  return new Proxy(target, {
    get(object, property) {
      if (property === WRAPPED) {
        return true;
      }

      // The target is the receiver, so getters and methods see the real object
      // (SDK classes keep #private fields, which a proxy cannot reach).
      const value: unknown = Reflect.get(object, property, object);
      if (typeof property === "symbol") {
        return typeof value === "function" ? bindOnce(bound, property, value, () => value.bind(object)) : value;
      }

      const descriptor = Reflect.getOwnPropertyDescriptor(object, property);
      if (descriptor !== undefined && descriptor.configurable === false && descriptor.writable === false) {
        return value; // a proxy must return frozen properties unchanged
      }

      const key = [...path, property].join(".");
      const operation = router.shape.routes.get(key);
      if (operation !== undefined && typeof value === "function") {
        return bindOnce(bound, property, value, () => instrument(value as AnyFunction, object, operation, router));
      }

      if (router.prefixes.has(key) && isObject(value)) {
        return bindOnce(bound, property, value, () => clientProxy(value, router, [...path, property]));
      }

      if (path.length === 0 && router.shape.rewrap.has(property) && typeof value === "function") {
        return bindOnce(bound, property, value, () => rewrapping(value as AnyFunction, object, router));
      }

      // Methods run against the real object; classes (which have a prototype) are left alone.
      if (isMethod(value)) {
        return bindOnce(bound, property, value, () => value.bind(object));
      }

      return value;
    },
    set(object, property, value) {
      return Reflect.set(object, property, value, object);
    },
  });
}

/** The same replacement for the same value, so `proxy.x === proxy.x` holds. */
function bindOnce(
  cache: Map<PropertyKey, { original: unknown; replacement: unknown }>,
  property: PropertyKey,
  original: unknown,
  make: () => unknown,
): unknown {
  const cached = cache.get(property);
  if (cached !== undefined && cached.original === original) {
    return cached.replacement;
  }

  const replacement = make();
  cache.set(property, { original, replacement });
  return replacement;
}

/** `withOptions()` returns a new client, which stays instrumented. */
function rewrapping(method: AnyFunction, target: object, router: Router): AnyFunction {
  return (...args: unknown[]) => {
    const result = Reflect.apply(method, target, args);
    return isObject(result) && detect(result, [router.shape]) !== undefined ? clientProxy(result, router, []) : result;
  };
}

// -- one call ------------------------------------------------------------------------------------

function instrument(method: AnyFunction, target: object, operation: Operation, router: Router): AnyFunction {
  return (...args: unknown[]) => {
    let params = isObject(args[0]) ? (args[0] as Record<string, unknown>) : {};
    const decision = decide(router, params);
    if (decision?.model !== undefined && isObject(args[0])) {
      params = { ...params, model: decision.model };
      args = [params, ...args.slice(1)];
    }

    const call = start(operation, router, params, decision);
    if (decision?.error !== undefined) {
      if (call !== null) {
        end(call, decision.error);
      }

      // Every routed method returns a promise, so the refusal arrives the same way.
      return Promise.reject(decision.error);
    }

    let result: unknown;
    try {
      result = Reflect.apply(method, target, args);
    } catch (error) {
      if (call !== null) {
        end(call, error);
      }

      throw error;
    }

    if (call === null) {
      return result;
    }

    return isThenable(result) ? observe(result, call, params) : complete(result, call, params);
  };
}

/** What Budget Guard does to this call; `null` when it runs as asked (or the guard fails). */
function decide(router: Router, params: Readonly<Record<string, unknown>>): Decision | null {
  try {
    const guard = router.tracer().guard;
    if (guard === null) {
      return null;
    }

    return guard.decide(router.provider, typeof params.model === "string" ? params.model : null);
  } catch (error) {
    log.warn("Budget Guard could not decide on a call; it runs as asked", error);
    return null;
  }
}

function start(operation: Operation, router: Router, params: Readonly<Record<string, unknown>>, decision: Decision | null): Call | null {
  try {
    const tracer = router.tracer();
    if (!tracer.recording) {
      return null;
    }

    const span = tracer.start(operation.name, "llm", null);
    if (!span.sampled) {
      return null;
    }

    span.provider = router.provider;
    operation.request(span, params);
    if (span.model) {
      span.name = `${operation.name} ${span.model}`;
    }

    if (decision !== null) {
      annotate(span, decision);
    }

    return { tracer, span, operation, started: performance.now() };
  } catch (error) {
    log.warn(`could not record a ${operation.name} call`, error);
    return null;
  }
}

/**
 * A promise-like result (the SDKs' APIPromise) is returned as a proxy: awaiting it
 * gives the recorded result, while its own methods, such as `withResponse()`,
 * still reach the original. The span ends however the caller consumes it.
 */
function observe(promise: PromiseLike<unknown>, call: Call, params: Readonly<Record<string, unknown>>): unknown {
  const recorded = new Promise<unknown>((resolve, reject) => {
    promise.then(resolve, reject);
  }).then(
    (value) => complete(value, call, params),
    (error: unknown) => {
      end(call, error);
      throw error;
    },
  );
  recorded.catch(() => undefined); // the caller handles the rejection, through either promise

  return new Proxy(promise, {
    get(object, property) {
      if (property === "then" || property === "catch" || property === "finally") {
        const method = recorded[property] as AnyFunction;
        return method.bind(recorded);
      }

      const value: unknown = Reflect.get(object, property, object);
      return isMethod(value) ? value.bind(object) : value;
    },
  });
}

function complete(result: unknown, call: Call, params: Readonly<Record<string, unknown>>): unknown {
  let accumulator: Accumulator | null = null;
  try {
    accumulator = call.operation.stream?.(params) ?? null;
  } catch (error) {
    log.warn("could not prepare to record a stream", error);
  }

  if (accumulator !== null && isAsyncIterable(result)) {
    return observeStream(result, call, accumulator);
  }

  respond(call, result);
  end(call, undefined);
  return result;
}

function respond(call: Call, response: unknown): void {
  try {
    call.operation.response(call.span, response);
  } catch (error) {
    log.warn(`could not read a ${call.operation.name} response`, error);
  }
}

function end(call: Call, error: unknown): void {
  try {
    if (error !== undefined) {
      call.span.recordError(error);
    }

    call.tracer.finish(call.span);
  } catch (failure) {
    log.warn(`could not finish a ${call.operation.name} span`, failure);
  }
}

// -- streams -------------------------------------------------------------------------------------

/** A stream dropped without being read to the end still produces its span. */
const abandoned = new FinalizationRegistry<() => void>((finish) => finish());

/**
 * Records a streamed response while handing every chunk through unchanged. Only
 * iteration is observed; `tee()` and `toReadableStream()` reach the original stream.
 */
function observeStream(stream: AsyncIterable<unknown>, call: Call, accumulator: Accumulator): unknown {
  try {
    call.span.setAttribute("pulse.stream", true);
  } catch (error) {
    log.warn("could not mark a stream", error);
  }

  const { add, finish, abandon, token } = streamRecorder(call, accumulator);
  const proxy: object = new Proxy(stream, {
    get(object, property) {
      if (property === Symbol.asyncIterator) {
        return () => iterate(object, proxy, add, finish);
      }

      const value: unknown = Reflect.get(object, property, object);
      return isMethod(value) ? value.bind(object) : value;
    },
  });
  abandoned.register(proxy, abandon, token);
  return proxy;
}

/**
 * The callbacks that record one stream. They live in their own function so that
 * `abandon`, which the finalization registry holds, cannot reach the proxy it
 * watches (closures share their enclosing scope).
 */
function streamRecorder(call: Call, accumulator: Accumulator) {
  let first = true;
  let done = false;
  const token = {};
  const finish = (error: unknown, complete: boolean) => {
    if (done) {
      return;
    }

    done = true;
    abandoned.unregister(token);
    try {
      accumulator.finish(call.span);
      if (!complete && error === undefined) {
        call.span.setAttribute("pulse.stream.incomplete", true);
      }
    } catch (failure) {
      log.warn("could not read a streamed response", failure);
    }

    end(call, error);
  };
  const add = (chunk: unknown) => {
    try {
      if (first) {
        first = false;
        const elapsed = performance.now() - call.started;
        call.span.setAttribute("pulse.time_to_first_token_ms", Math.round(elapsed * 10) / 10);
      }

      accumulator.add(chunk);
    } catch (error) {
      log.warn("could not read a stream chunk", error);
    }
  };
  const abandon = () => finish(undefined, false);
  return { add, finish, abandon, token };
}

function iterate(
  stream: AsyncIterable<unknown>,
  owner: object,
  add: (chunk: unknown) => void,
  finish: (error: unknown, complete: boolean) => void,
): AsyncIterableIterator<unknown> {
  const iterator = stream[Symbol.asyncIterator]();
  const observer: AsyncIterableIterator<unknown> & { owner: object } = {
    owner, // keeps the stream's proxy alive while it is being read
    async next(...args: [] | [unknown]) {
      let result: IteratorResult<unknown>;
      try {
        result = await iterator.next(...args);
      } catch (error) {
        finish(error, false);
        throw error;
      }

      if (result.done === true) {
        finish(undefined, true);
      } else {
        add(result.value);
      }

      return result;
    },
    async return(value?: unknown) {
      finish(undefined, false);
      return iterator.return === undefined ? { done: true, value } : iterator.return(value);
    },
    async throw(error?: unknown) {
      finish(error, false);
      if (iterator.throw === undefined) {
        throw error;
      }

      return iterator.throw(error);
    },
    [Symbol.asyncIterator]() {
      return observer;
    },
  };
  return observer;
}
