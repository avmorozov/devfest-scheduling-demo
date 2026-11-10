const timelines = new WeakMap();
const origin = Date.UTC(2026, 0, 1);
const minute = 60_000;
const at = value => new Date(origin + value * minute);
const minutes = date => Math.round((date.valueOf() - origin) / minute);

export function createTimeline(element, server) {
    const items = new vis.DataSet();
    const groups = new vis.DataSet();
    const state = { items, groups, revision: -1, end: 0, pending: false, queued: null };
    const timeline = new vis.Timeline(element, items, groups, {
        start: at(0),
        end: at(105),
        min: at(0),
        max: at(1440),
        zoomMin: 10 * minute,
        zoomMax: 1440 * minute,
        snap: date => at(minutes(date)),
        format: { minorLabels: date => String(minutes(date)) },
        showMajorLabels: false,
        showCurrentTime: false,
        stack: true,
        verticalScroll: true,
        maxHeight: 460,
        orientation: { axis: "top", item: "top" },
        margin: { item: { horizontal: 0, vertical: 12 }, axis: 12 },
        editable: { updateTime: true, updateGroup: true, add: false, remove: false },
        onMove: async (item, done) => {
            if (state.pending) {
                done(null);
                return;
            }

            const start = minutes(item.start);
            const end = minutes(item.end);
            let accepted = false;
            state.pending = true;
            try {
                accepted = await server.invokeMethodAsync("CommitMove", {
                    revision: state.revision, id: item.id, resource: item.group,
                    start, duration: end - start
                });
            } catch (error) {
                console.warn(error);
            } finally {
                done(accepted ? { ...item, start: at(start), end: at(end) } : null);
                state.pending = false;
                if (state.queued) {
                    const [plan, selection] = state.queued;
                    state.queued = null;
                    renderPlan(element, plan, selection);
                }
            }
        }
    });

    timeline.on("select", event => {
        server.invokeMethodAsync("Select", event.items[0] ?? null).catch(console.warn);
    });

    state.timeline = timeline;
    timelines.set(element, state);
}

export function renderPlan(element, plan, selectedId) {
    const state = timelines.get(element);
    if (state.pending) {
        state.queued = [plan, selectedId];
        return;
    }

    if (state.revision !== plan.revision) {
        const initial = state.revision < 0;
        const wasEmpty = state.items.length === 0;
        const operations = plan.operations;
        const orders = [...new Set(operations.map(operation => operation.order))].sort();
        const resources = [...plan.resources]
            .sort((first, second) => first.name.localeCompare(second.name, "ru", { numeric: true }));

        state.items.clear();
        state.groups.clear();
        state.groups.add(resources.map(resource => ({ id: resource.id, content: resourceLabel(resource) })));
        state.items.add(operations.map(operation => ({
            id: operation.id,
            group: operation.resource,
            start: at(operation.start),
            end: at(operation.start + operation.duration),
            content: label(`${operation.order} · ${operation.name}`),
            className: `order-${orders.indexOf(operation.order) % 5}`,
            type: "range"
        })));

        state.revision = plan.revision;
        state.end = Math.max(0, ...operations.map(operation => operation.start + operation.duration));
        if (initial || (wasEmpty && operations.length > 0))
            setWindow(element, null);
    }

    state.timeline.setSelection(selectedId ? [selectedId] : []);
}

function label(text) {
    const span = document.createElement("span");
    span.textContent = text;
    return span;
}

function resourceLabel(resource) {
    const container = document.createElement("span");
    container.className = "resource-label";
    container.append(label(resource.name));

    const summary = label("Нет доступности");
    summary.className = "resource-capacity";
    if (resource.periods.length > 0) {
        const capacities = resource.periods.map(period => period.capacity);
        const minimum = Math.min(...capacities);
        const maximum = Math.max(...capacities);
        summary.textContent = minimum === maximum ? `Ёмкость ${maximum}` : `Ёмкость ${minimum}–${maximum}`;
        container.title = resource.periods
            .map(period => `${period.start}–${period.end} мин · ёмкость ${period.capacity}`)
            .join("\n");
    }

    container.append(summary);
    return container;
}

export function setWindow(element, length) {
    const state = timelines.get(element);
    state.timeline.setWindow(at(0), at(length ?? Math.min(1440, Math.max(45, state.end + 10))));
}

export function redraw(element) {
    timelines.get(element).timeline.redraw();
}

export function dispose(element) {
    timelines.get(element)?.timeline.destroy();
    timelines.delete(element);
}
