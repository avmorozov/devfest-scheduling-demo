const editors = new WeakMap();

export function createEditor(element, value) {
    editors.set(element, CodeMirror(element, {
        value,
        mode: "text/x-csharp",
        theme: "fluent",
        lineNumbers: true,
        indentUnit: 4,
        viewportMargin: 20,
        screenReaderLabel: "Исходный код C#"
    }));
}

export function refreshEditor(element) {
    editors.get(element).refresh();
}

export function readEditor(element) {
    return editors.get(element).getValue();
}
