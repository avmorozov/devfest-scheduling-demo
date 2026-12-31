const timelines = new WeakMap();
const minute = 60_000;
const svgNamespace = 'http://www.w3.org/2000/svg';

export function createTimeline(element, server, horizon, startDate, operations) {
    if (timelines.has(element))
        return;

    const origin = Date.parse(`${startDate}T00:00:00Z`);
    const at = value => new Date(origin + value * minute);
    const minutes = date => Math.round((date.valueOf() - origin) / minute);
    const items = new vis.DataSet();
    const groups = new vis.DataSet();
    const state = { items, groups, revision: -1, horizon, at, operations: [], capacities: new Map(), pending: false, queued: null };
    const [firstMinute, lastMinute] = planWindow(operations, horizon);
    const timeline = new vis.Timeline(element, items, groups, {
        start: at(firstMinute),
        end: at(lastMinute),
        min: at(0),
        max: at(horizon),
        zoomMin: 10 * minute,
        zoomMax: horizon * minute,
        snap: date => at(minutes(date)),
        format: { minorLabels: (date, scale) => formatTick(at(minutes(date)), scale) },
        showMajorLabels: false,
        showCurrentTime: false,
        stack: false,
        verticalScroll: true,
        zoomKey: "ctrlKey",
        maxHeight: 460,
        orientation: { axis: "top", item: "top" },
        margin: { item: { horizontal: 0, vertical: 12 }, axis: 12 },
        editable: { updateTime: true, updateGroup: true, add: false, remove: false },
        onMoving: (item, done) => {
            const capacity = state.capacities.get(item.group);
            done({ ...item, subgroup: Math.min(capacity, Math.max(1, item.subgroup)) });
        },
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
                    const [plan, selection, idlePeriods] = state.queued;
                    state.queued = null;
                    renderPlan(element, plan, selection, idlePeriods);
                }
            }
        }
    });

    timeline.on("select", event => {
        server.invokeMethodAsync("Select", event.items[0] ?? null).catch(console.warn);
    });

    state.timeline = timeline;
    state.panel = element.querySelector(".vis-panel.vis-center");
    state.arrows = document.createElementNS(svgNamespace, "svg");
    state.arrows.classList.add("dependency-arrows");
    state.arrows.setAttribute("aria-hidden", "true");
    state.panel.append(state.arrows);
    for (const event of ["changed", "rangechange", "scroll"])
        timeline.on(event, () => queueArrows(state));
    timelines.set(element, state);
}

export function renderPlan(element, plan, selectedId, idlePeriods) {
    const state = timelines.get(element);
    if (state.pending) {
        state.queued = [plan, selectedId, idlePeriods];
        return;
    }

    if (state.revision !== plan.revision) {
        if (state.horizon !== plan.horizonMinutes) {
            state.horizon = plan.horizonMinutes;
            state.timeline.setOptions({
                min: state.at(0),
                max: state.at(state.horizon),
                zoomMax: state.horizon * minute
            });
        }

        const operations = plan.operations;
        const pending = new Set(plan.pendingOperations);
        const orders = [...new Set(operations.map(operation => operation.order))].sort();
        const orderColors = new Map(orders.map((order, index) => [order, index % 5]));
        const resources = [...plan.resources]
            .sort((first, second) => first.name.localeCompare(second.name, "ru", { numeric: true }));
        state.capacities = new Map(resources.map(resource => [resource.id,
            resource.periods.reduce((maximum, period) => Math.max(maximum, period.capacity), 0)]));
        const places = operationPlaces(operations, state.capacities);

        state.items.clear();
        state.groups.clear();
        state.groups.add(resources.map(resource => ({
            id: resource.id,
            content: resourceLabel(resource, state.at),
            subgroupOrder: "subgroup"
        })));
        // Reserve each place for the whole calendar, even when it has no operation in view.
        // The first subgroup reserves room for the idle labels.
        state.items.add(resources.flatMap(resource => Array.from({ length: state.capacities.get(resource.id) + 1 }, (_, subgroup) => ({
            group: resource.id,
            subgroup,
            start: state.at(0),
            end: state.at(state.horizon),
            type: "range",
            content: "",
            className: subgroup === 0 ? "resource-idle-space" : "operation-place-space",
            selectable: false,
            editable: false
        }))));
        state.items.add(resources.flatMap(resource => unavailablePeriods(resource, state.horizon, state.at)));
        state.items.add(resources.filter(resource => Object.hasOwn(idlePeriods, resource.id))
            .flatMap(resource => idleBackground(resource, idlePeriods[resource.id], state.at)));
        state.items.add(operations.map(operation => ({
            id: operation.id,
            group: operation.resource,
            subgroup: places.get(operation.id),
            start: state.at(operation.start),
            end: state.at(operation.start + operation.duration),
            content: operationLabel(operation, state.at),
            className: `order-${orderColors.get(operation.order)}${pending.has(operation.id) ? " pending-operation" : ""}`,
            type: "range"
        })));

        state.operations = operations;
        state.revision = plan.revision;
        fitPlan(state, operations);
    }

    state.selectedId = selectedId;
    state.timeline.setSelection(selectedId ? [selectedId] : []);
    queueArrows(state);
}

function operationPlaces(operations, capacities) {
    const tailsByResource = new Map([...capacities].map(([resource, capacity]) => [resource, Array(capacity).fill(-Infinity)]));
    const places = new Map();
    // Match the aligner's resource queues: keep the original order for equal starts and use the first free place.
    for (const operation of operations.toSorted((first, second) => first.start - second.start)) {
        const tails = tailsByResource.get(operation.resource);
        let place = tails.findIndex(end => end <= operation.start);
        if (place < 0 && tails.length > 0) {
            // A manual edit can leave a capacity violation. Draw it on the first place that becomes free.
            place = tails.reduce((earliest, end, index) => end < tails[earliest] ? index : earliest, 0);
        }
        if (place >= 0)
            tails[place] = Math.max(tails[place], operation.start + operation.duration);
        places.set(operation.id, place + 1);
    }
    return places;
}

function queueArrows(state) {
    if (state.frame != null)
        return;

    state.frame = requestAnimationFrame(() => {
        state.frame = null;
        drawArrows(state);
    });
}

function drawArrows(state) {
    state.arrows.replaceChildren();
    const selected = state.operations.find(operation => operation.id === state.selectedId);
    if (!selected)
        return;

    const panel = state.panel.getBoundingClientRect();
    const originX = panel.left + state.panel.clientLeft;
    const originY = panel.top + state.panel.clientTop;
    const boxes = new Map();
    for (const label of state.panel.querySelectorAll("[data-operation-id]")) {
        const bar = label.closest(".vis-range");
        if (bar)
            boxes.set(label.dataset.operationId, bar.getBoundingClientRect());
    }

    const operations = state.operations.filter(operation => operation.order === selected.order)
        .sort((first, second) => first.step - second.step);
    const paths = [];
    for (const [index, operation] of operations.entries()) {
        const target = boxes.get(operation.id);
        if (!target?.width)
            continue;

        for (const id of operation.predecessors ?? (index ? [operations[index - 1].id] : [])) {
            const source = boxes.get(id);
            if (!source?.width)
                continue;

            const x1 = source.right - originX;
            const x2 = target.left - originX;
            const y1 = source.top - originY + source.height / 2;
            const y2 = target.top - originY + target.height / 2;
            const stub = 8;
            const bendY = Math.abs(y1 - y2) >= 16
                ? (y1 + y2) / 2
                : Math.max(2, Math.min(source.top, target.top) - originY - 7);
            paths.push(`M ${x1} ${y1} h ${stub} V ${bendY} H ${x2 - stub} V ${y2} H ${x2}`);

            paths.push(`M ${x2 - 5} ${y2 - 3} L ${x2} ${y2} L ${x2 - 5} ${y2 + 3}`);
        }
    }

    if (paths.length) {
        const path = document.createElementNS(svgNamespace, "path");
        path.setAttribute("d", paths.join(" "));
        state.arrows.append(path);
    }
}

function idleBackground(resource, periods, at) {
    const items = [];
    for (const gap of periods) {
        const fullyIdle = gap.free === gap.capacity;
        for (const available of resource.periods) {
            const start = Math.max(gap.start, available.start);
            const end = Math.min(gap.end, available.end);
            if (available.capacity === 0 || end <= start)
                continue;
            const content = label("");
            const detail = label(fullyIdle ? `Простой · ${end - start} мин` : `Свободно ${gap.free} из ${gap.capacity}`);
            detail.className = "idle-detail";
            const compact = label(`${gap.free}/${gap.capacity}`);
            compact.className = "idle-compact";
            content.append(detail, compact);
            items.push({
                group: resource.id,
                start: at(start),
                end: at(end),
                type: "background",
                content,
                className: "resource-idle",
                style: `--idle-density: ${gap.free / gap.capacity}`,
                selectable: false,
                editable: false
            });
        }
    }
    return items;
}

function unavailablePeriods(resource, horizon, at) {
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

const calendarDate = new Intl.DateTimeFormat("ru-RU", { dateStyle: "short", timeZone: "UTC" });
const axisDate = new Intl.DateTimeFormat("ru-RU", { day: "2-digit", month: "2-digit", timeZone: "UTC" });
const clockTime = new Intl.DateTimeFormat("ru-RU", {
    hour: "2-digit", minute: "2-digit", hourCycle: "h23", timeZone: "UTC"
});

function formatTime(date) {
    return `${calendarDate.format(date)} ${clockTime.format(date)}`;
}

function formatTick(date, scale) {
    if ((date.getUTCHours() === 0 && date.getUTCMinutes() === 0) || scale === "day" || scale === "weekday")
        return axisDate.format(date);
    return clockTime.format(date);
}

function operationLabel(operation, at) {
    const order = /^\d+$/.test(operation.order) ? `№${operation.order}` : operation.order;
    const text = `${order} · ${operation.name}`;
    const content = label(text);
    content.dataset.operationId = operation.id;
    const start = formatTime(at(operation.start));
    const end = formatTime(at(operation.start + operation.duration));
    content.title = `${text}\n${start}–${end} · ${operation.duration} мин`;
    return content;
}

function resourceLabel(resource, at) {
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
            .map(period => `${formatTime(at(period.start))}–${formatTime(at(period.end))} · ёмкость ${period.capacity}`)
            .join("\n");
    }

    container.append(summary);
    return container;
}

function planWindow(operations, horizon) {
    let first = operations[0]?.start ?? 0;
    let last = 0;
    for (const operation of operations) {
        first = Math.min(first, operation.start);
        last = Math.max(last, operation.start + operation.duration);
    }
    const start = Math.max(0, first - 10);
    const end = Math.min(horizon, Math.max(start + 45, last + 10));
    return [Math.max(0, Math.min(start, end - 45)), end];
}

function fitPlan(state, operations) {
    const [start, end] = planWindow(operations, state.horizon);
    state.timeline.setWindow(state.at(start), state.at(end), { animation: false });
}

export function redraw(element) {
    timelines.get(element).timeline.redraw();
}

export function dispose(element) {
    const state = timelines.get(element);
    if (state?.frame != null)
        cancelAnimationFrame(state.frame);
    state?.timeline.destroy();
    timelines.delete(element);
}
