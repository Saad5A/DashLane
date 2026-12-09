/* Home route map: real road geometry for popular routes; hovering a row highlights it with a travelling dot. */
(() => {
    'use strict';
    const element = document.getElementById('dash-routes-map');
    if (!element || !window.L || !window.DashLaneMap) return;
    const rows = [...document.querySelectorAll('[data-route-from]')];
    const map = DashLaneMap.create(element, { zoomControl: false, interactive: false, zoomSnap: .5 });
    const routes = new Map();
    let active, traveller, highlight;

    function select(row, animate) {
        const key = `${row.dataset.routeFrom}/${row.dataset.routeTo}`;
        const points = routes.get(key);
        if (!points || active === key) return;
        active = key;
        rows.forEach(item => item.toggleAttribute('aria-current', item === row));
        traveller?.remove();
        if (highlight) map.removeLayer(highlight.group);
        highlight?.pins?.forEach(pin => map.removeLayer(pin));
        highlight = DashLaneMap.route(map, points, { animate });
        highlight.pins = [DashLaneMap.pin(map, points[0], 'origin'), DashLaneMap.pin(map, points.at(-1), 'destination')];
        traveller = DashLaneMap.traveller(highlight.line, 6);
    }

    Promise.all(rows.map(async row => {
        const key = `${row.dataset.routeFrom}/${row.dataset.routeTo}`;
        try {
            const response = await fetch(`/locations/hub-route?from=${encodeURIComponent(row.dataset.routeFrom)}&to=${encodeURIComponent(row.dataset.routeTo)}`);
            if (!response.ok) return;
            const result = await response.json();
            routes.set(key, result.points.map(point => [point.latitude, point.longitude]));
        } catch { /* A route without geometry simply isn't drawn. */ }
    })).then(() => {
        const all = [...routes.values()];
        if (!all.length) return;
        all.forEach(points => L.polyline(points, { color: '#0b0b0a', weight: 3, opacity: .22, lineCap: 'round', interactive: false }).addTo(map));
        map.fitBounds(L.latLngBounds(all.flat()), { padding: [28, 28] });
        element.dataset.ready = 'true';
        select(rows[0], true);
        rows.forEach(row => {
            row.addEventListener('mouseenter', () => select(row, false));
            row.addEventListener('focus', () => select(row, false));
        });
    });
})();
