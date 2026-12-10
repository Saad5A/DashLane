// Maps visualize stored endpoints; all admin decisions are authenticated MVC form posts.
document.querySelectorAll('[data-ops-map]').forEach(container => {
    if (!window.L) { container.textContent = 'Map unavailable. Stored route details remain in the table.'; return; }
    const node = document.getElementById('ops-map-data');
    const routes = node ? JSON.parse(node.textContent) : [];
    const map = L.map(container, { scrollWheelZoom: false }).setView([43.62, -79.57], 10);
    L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', { attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>', maxZoom: 19 }).addTo(map);
    const bounds = [];
    routes.forEach(route => {
        if ([route.originLatitude, route.originLongitude, route.destinationLatitude, route.destinationLongitude].some(v => v == null || !Number.isFinite(v))) return;
        const points = [[route.originLatitude, route.originLongitude], [route.destinationLatitude, route.destinationLongitude]];
        const label = document.createElement('span'); label.textContent = `${route.origin} → ${route.destination}`;
        L.polyline(points, { color: '#a85b00', weight: 3, opacity: .65 }).addTo(map).bindPopup(label);
        points.forEach(point => L.circleMarker(point, { radius: 4, color: '#121110', fillColor: '#ffbd21', fillOpacity: 1 }).addTo(map));
        bounds.push(...points);
    });
    if (bounds.length) map.fitBounds(bounds, { padding: [24, 24], maxZoom: 13 });
});
const drawer = document.querySelector('.ops-drawer');
if (drawer) {
    drawer.querySelector('[tabindex="-1"]')?.focus();
    document.querySelectorAll('.ops-header,#ops-main > :not(.ops-drawer):not(.ops-backdrop)').forEach(node => node.inert = true);
    drawer.addEventListener('keydown', event => {
        if (event.key === 'Escape') drawer.querySelector('[data-close-drawer]')?.click();
        if (event.key !== 'Tab') return;
        const nodes = [...drawer.querySelectorAll('a[href],button,input:not([type="hidden"]),textarea,[tabindex="0"]')].filter(node => !node.disabled && node.getClientRects().length);
        if (!nodes.length) return;
        const first = nodes[0], last = nodes[nodes.length - 1];
        if (event.shiftKey && (document.activeElement === first || document.activeElement.tabIndex < 0)) { event.preventDefault(); last.focus(); }
        else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
    });
}
