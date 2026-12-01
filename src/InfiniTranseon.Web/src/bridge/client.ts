import {
  PROTOCOL_VERSION,
  type BridgeError,
  type EventEnvelope,
  type EventName,
  type Events,
  type MethodName,
  type Methods,
  type RequestEnvelope,
  type ResponseEnvelope,
} from './protocol';

/** A transport moves envelopes between the page and a backend (the real host or the mock). */
export interface Transport {
  send(request: RequestEnvelope): void;
  onMessage(listener: (message: ResponseEnvelope | EventEnvelope) => void): void;
}

interface WebViewHost {
  postMessage(message: string): void;
  addEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
}

declare global {
  interface Window {
    chrome?: { webview?: WebViewHost };
  }
}

export class BridgeCallError extends Error implements BridgeError {
  readonly code: string;
  constructor(error: BridgeError) {
    super(error.message ?? error.code);
    this.code = error.code;
  }
}

type Pending = { resolve: (value: unknown) => void; reject: (error: BridgeCallError) => void };

let transport: Transport | null = null;
let ready: Promise<void> | null = null;
let nextId = 1;
const pending = new Map<string, Pending>();
const listeners = new Map<EventName, Set<(data: unknown) => void>>();

function webViewTransport(host: WebViewHost): Transport {
  return {
    send: (request) => host.postMessage(JSON.stringify(request)),
    onMessage: (listener) =>
      host.addEventListener('message', (event) => {
        const data = typeof event.data === 'string' ? JSON.parse(event.data) : event.data;
        listener(data as ResponseEnvelope | EventEnvelope);
      }),
  };
}

function dispatch(message: ResponseEnvelope | EventEnvelope) {
  if (!message || message.v !== PROTOCOL_VERSION) {
    console.warn('bridge: ignored message with unexpected version', message);
    return;
  }
  if (message.kind === 'response') {
    const entry = pending.get(message.id);
    if (!entry) return;
    pending.delete(message.id);
    if (message.ok) entry.resolve(message.result);
    else entry.reject(new BridgeCallError(message.error));
    return;
  }
  if (message.kind === 'event') {
    const handlers = listeners.get(message.event);
    if (handlers && handlers.size > 0) handlers.forEach((handler) => handler(message.data));
    // An event that arrives before the page has subscribed (e.g. the startup update prompt racing
    // the first render) is held and delivered to the first subscriber instead of being lost.
    else unclaimed.set(message.event, [...(unclaimed.get(message.event) ?? []), message.data]);
  }
}

const unclaimed = new Map<EventName, unknown[]>();

/** Connects to the host when running inside WebView2, otherwise to the in-page mock backend. */
export function connect(): Promise<void> {
  if (ready) return ready;
  const forceMock = new URLSearchParams(window.location.search).has('mock');
  const host = window.chrome?.webview;
  ready = (async () => {
    if (host && !forceMock) {
      transport = webViewTransport(host);
    } else {
      const { createMockTransport } = await import('./mock');
      transport = createMockTransport();
    }
    transport.onMessage(dispatch);
  })();
  return ready;
}

export async function call<M extends MethodName>(
  method: M,
  params: Methods[M]['params'],
): Promise<Methods[M]['result']> {
  await connect();
  const id = `r${nextId++}`;
  return new Promise((resolve, reject) => {
    pending.set(id, { resolve: resolve as (value: unknown) => void, reject });
    transport!.send({ v: PROTOCOL_VERSION, kind: 'request', id, method, params });
  });
}

export function on<E extends EventName>(event: E, handler: (data: Events[E]) => void): () => void {
  let set = listeners.get(event);
  if (!set) {
    set = new Set();
    listeners.set(event, set);
  }
  const wrapped = handler as (data: unknown) => void;
  set.add(wrapped);
  const held = unclaimed.get(event);
  if (held) {
    unclaimed.delete(event);
    queueMicrotask(() => held.forEach((data) => wrapped(data)));
  }
  return () => set!.delete(wrapped);
}

export function errorCode(error: unknown): string {
  if (error instanceof BridgeCallError) return error.code;
  if (error instanceof Error) return error.message;
  return String(error);
}
