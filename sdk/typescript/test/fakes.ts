/**
 * Small stand-ins for the OpenAI and Anthropic SDK clients, with the parts that
 * matter to wrap(): resources reached by property, `#private` fields, a promise
 * subclass with extra methods (APIPromise), and async-iterable streams.
 */

export class FakeAPIPromise<T> extends Promise<T> {
  readonly #source: () => Promise<T>;
  #parsed: Promise<T> | undefined;

  static override get [Symbol.species]() {
    return Promise;
  }

  constructor(source: () => Promise<T>) {
    super((resolve) => resolve(undefined as T));
    this.#source = source;
  }

  #parse(): Promise<T> {
    this.#parsed ??= this.#source();
    return this.#parsed;
  }

  override then<A = T, B = never>(
    onFulfilled?: ((value: T) => A | PromiseLike<A>) | null,
    onRejected?: ((reason: unknown) => B | PromiseLike<B>) | null,
  ): Promise<A | B> {
    return this.#parse().then(onFulfilled, onRejected);
  }

  async withResponse(): Promise<{ data: T; response: { status: number } }> {
    return { data: await this.#parse(), response: { status: 200 } };
  }
}

export class FakeStream<T> implements AsyncIterable<T> {
  readonly #items: T[];
  readonly controller = new AbortController();
  #failAfter: number | undefined;

  constructor(items: T[], failAfter?: number) {
    this.#items = items;
    this.#failAfter = failAfter;
  }

  async *[Symbol.asyncIterator](): AsyncGenerator<T> {
    let count = 0;
    for (const item of this.#items) {
      if (this.#failAfter !== undefined && count === this.#failAfter) {
        throw new Error("connection reset");
      }

      count += 1;
      yield item;
    }
  }

  tee(): [FakeStream<T>, FakeStream<T>] {
    return [new FakeStream(this.#items), new FakeStream(this.#items)];
  }
}

type Handler = (body: Record<string, unknown>) => unknown;

class Resource {
  readonly #handler: Handler;
  readonly calls: Array<Record<string, unknown>> = [];

  constructor(handler: Handler) {
    this.#handler = handler;
  }

  create(body: Record<string, unknown>, _options?: unknown): FakeAPIPromise<unknown> {
    this.calls.push(body);
    return new FakeAPIPromise(async () => this.#handler(body));
  }
}

export interface Replies {
  chat?: Handler;
  responses?: Handler;
  embeddings?: Handler;
  messages?: Handler;
}

const unexpected: Handler = () => {
  throw new Error("unexpected call");
};

export class OpenAI {
  readonly #apiKey: string;
  baseURL = "https://api.openai.com/v1";
  readonly chat: { completions: Resource };
  readonly responses: Resource;
  readonly embeddings: Resource;

  constructor(readonly replies: Replies = {}) {
    this.#apiKey = "sk-test";
    this.chat = { completions: new Resource(replies.chat ?? unexpected) };
    this.responses = new Resource(replies.responses ?? unexpected);
    this.embeddings = new Resource(replies.embeddings ?? unexpected);
  }

  get apiKey(): string {
    return this.#apiKey;
  }

  withOptions(options: { baseURL: string }): OpenAI {
    const copy = new OpenAI(this.replies);
    copy.baseURL = options.baseURL;
    return copy;
  }

  /** Reads #private state through `this`, which fails if `this` is a proxy. */
  authHeaders(): Record<string, string> {
    return { Authorization: `Bearer ${this.#apiKey}` };
  }
}

export class Anthropic {
  readonly messages: Resource;

  constructor(replies: Replies = {}) {
    this.messages = new Resource(replies.messages ?? unexpected);
  }
}
