const editors = new Map();

export function createEditor(editorId, element, value, server) {
    if (!element?.isConnected)
        return;

    const editor = CodeMirror(element, {
        value,
        mode: "text/x-csharp",
        theme: "fluent",
        lineNumbers: true,
        indentUnit: 4,
        viewportMargin: 20,
        screenReaderLabel: "Исходный код C#"
    });
    const state = { editor, server, saved: value, timer: null, pending: Promise.resolve(), disposed: false };
    editors.set(editorId, state);
    editor.on("change", () => {
        clearTimeout(state.timer);
        state.timer = setTimeout(() => saveDraft(state).catch(console.warn), 650);
    });
    editor.on("blur", () => saveDraft(state).catch(console.warn));
}

function saveDraft(state) {
    clearTimeout(state.timer);
    state.pending = state.pending.catch(() => false).then(async () => {
        if (state.disposed)
            return true;

        const text = state.editor.getValue();
        if (text === state.saved)
            return true;

        const saved = await state.server.invokeMethodAsync("SaveDraft", text);
        if (saved)
            state.saved = text;
        return saved;
    });
    return state.pending;
}

export function refreshEditor(editorId) {
    editors.get(editorId)?.editor.refresh();
}

export async function flushEditors() {
    const results = await Promise.all([...editors.values()].map(saveDraft));
    return results.every(Boolean);
}

export function disposeEditor(editorId) {
    const state = editors.get(editorId);
    if (state) {
        state.disposed = true;
        clearTimeout(state.timer);
        editors.delete(editorId);
    }
}
