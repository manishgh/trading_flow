export function normalizeTicker(value) {
    return String(value || "").trim().toUpperCase();
}

export function createNamedEventStream(url, eventName, handlers) {
    const source = new EventSource(url);
    handlers.onState?.("connecting", "Connecting to the live server feed.");

    source.addEventListener("open", () => handlers.onState?.("connected", "Live server feed connected."));
    source.addEventListener(eventName, event => {
        try {
            handlers.onMessage?.(JSON.parse(event.data));
            handlers.onState?.("connected", "Live server feed connected.");
        } catch (error) {
            handlers.onState?.("partial", "A live update could not be decoded; existing values were preserved.");
            handlers.onDecodeError?.(error);
        }
    });
    source.addEventListener("error", () => {
        const state = source.readyState === EventSource.CLOSED ? "disconnected" : "reconnecting";
        const detail = state === "disconnected"
            ? "Live server feed disconnected. Values remain visible but may be stale."
            : "Live server feed interrupted; reconnecting automatically.";
        handlers.onState?.(state, detail);
    });

    return source;
}
