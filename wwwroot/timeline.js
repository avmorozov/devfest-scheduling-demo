const timelines = new WeakMap();
const origin = Date.UTC(2026, 0, 1);
const minute = 60_000;
const at = value => new Date(origin + value * minute);
const minutes = date => Math.round((date.valueOf() - origin) / minute);

export function createTimeline(element, server, horizon, minutesPerDay) {
    const items = new vis.DataSet();
    const groups = new vis.DataSet();
    const state = { items, groups, revision: -1, horizon, minutesPerDay, pending: false, queued: null };
    const timeline = new vis.Timeline(element, items, groups, {
        start: at(0),
        end: at(105),
        min: at(0),
        max: at(horizon),
        zoomMin: 10 * minute,
        zoomMax: horizon * minute,
        snap: date => at(minutes(date)),
        format: { minorLabels: (date, scale) => formatTick(minutes(date), scale, minutesPerDay) },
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
        const operations = plan.operations;
        const orders = [...new Set(operations.map(operation => operation.order))].sort();
        const resources = [...plan.resources]
            .sort((first, second) => first.name.localeCompare(second.name, "ru", { numeric: true }));

        state.items.clear();
        state.groups.clear();
        state.groups.add(resources.map(resource => ({ id: resource.id, content: resourceLabel(resource, state.minutesPerDay) })));
        state.items.add(resources.flatMap(resource => unavailablePeriods(resource, state.horizon)));
        state.items.add(operations.map(operation => ({
            id: operation.id,
            group: operation.resource,
            start: at(operation.start),
            end: at(operation.start + operation.duration),
            content: operationLabel(operation, state.minutesPerDay),
            className: `order-${orders.indexOf(operation.order) % 5}`,
            type: "range"
        })));

        state.revision = plan.revision;
        fitPlan(state, operations);
    }

    state.timeline.setSelection(selectedId ? [selectedId] : []);
}

function unavailablePeriods(resource, horizon) {
    const items = [];
    let availableEnd = 0;
    const addGap = end => {
        if (end <= availableEnd)
            return;

        items.push({
            group: resource.id,
            start: at(availableEnd),
            end: at(end),
            type: "background",
            className: "resource-unavailable",
            selectable: false,
            editable: false
        });
    };

    for (const period of resource.periods) {
        if (period.capacity === 0)
            continue;

        addGap(period.start);
        availableEnd = period.end;
    }

    addGap(horizon);
    return items;
}

function label(text) {
    const span = document.createElement("span");
    span.textContent = text;
    return span;
}

function formatClock(value, minutesPerDay) {
    const withinDay = value % minutesPerDay;
    const hour = String(Math.floor(withinDay / 60)).padStart(2, "0");
    const minute = String(withinDay % 60).padStart(2, "0");
    return `${hour}:${minute}`;
}

function formatTime(value, minutesPerDay) {
    return `Д${Math.floor(value / minutesPerDay) + 1} ${formatClock(value, minutesPerDay)}`;
}

function formatTick(value, scale, minutesPerDay) {
    if (value % minutesPerDay === 0 || scale === "day" || scale === "weekday")
        return `День ${Math.floor(value / minutesPerDay) + 1}`;
    return formatClock(value, minutesPerDay);
}

function operationLabel(operation, minutesPerDay) {
    const order = /^\d+$/.test(operation.order) ? `№${operation.order}` : operation.order;
    const text = `${order} · ${operation.name}`;
    const content = label(text);
    const start = formatTime(operation.start, minutesPerDay);
    const end = formatTime(operation.start + operation.duration, minutesPerDay);
    content.title = `${text}\n${start}–${end} · ${operation.duration} мин`;
    return content;
}

function resourceLabel(resource, minutesPerDay) {
    const container = document.createElement("span");
    container.className = "resource-label";
    container.append(label(resource.name));

    const summary = label("Нет доступности");
    summary.className = "resource-capacity";
    if (resource.periods.some(period => period.capacity > 0)) {
        const capacities = resource.periods.map(period => period.capacity);
        const minimum = Math.min(...capacities);
        const maximum = Math.max(...capacities);
        summary.textContent = minimum === maximum ? `Ёмкость ${maximum}` : `Ёмкость ${minimum}–${maximum}`;
        container.title = resource.periods
            .map(period => `${formatTime(period.start, minutesPerDay)}–${formatTime(period.end, minutesPerDay)} · ёмкость ${period.capacity}`)
            .join("\n");
    }

    container.append(summary);
    return container;
}

function fitPlan(state, operations) {
    const first = operations.length ? Math.min(...operations.map(operation => operation.start)) : 0;
    const last = Math.max(0, ...operations.map(operation => operation.start + operation.duration));
    const start = Math.max(0, first - 10);
    const end = Math.min(state.horizon, Math.max(start + 45, last + 10));
    state.timeline.setWindow(at(Math.max(0, Math.min(start, end - 45))), at(end), { animation: false });
}

export function redraw(element) {
    timelines.get(element).timeline.redraw();
}

export function dispose(element) {
    timelines.get(element)?.timeline.destroy();
    timelines.delete(element);
}
