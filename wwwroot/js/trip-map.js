/* Live trip map: real road route between pickup and destination, plus the driver's last reported position. */
(() => {
    'use strict';
    const element = document.getElementById('trip-live-map');
    if (!element || !window.L || !window.DashLaneMap) return;
    const parse = value => value ? value.split(',').map(Number) : null;
    const pickup = parse(element.dataset.pickup), destination = parse(element.dataset.destination);
    let driver = parse(element.dataset.driver);
    const map = DashLaneMap.create(element);
    DashLaneMap.pin(map, pickup, 'origin');
    DashLaneMap.pin(map, destination, 'destination');
    let carMarker = driver ? DashLaneMap.car(map, driver) : null;
    map.fitBounds(L.latLngBounds([pickup, destination, ...(driver ? [driver] : [])]), { padding: [48, 48] });

    const setText = (id, text) => { const node = document.getElementById(id); if (node) node.textContent = text; };

    fetch(element.dataset.route, { cache: 'no-store' })
        .then(response => response.ok ? response.json() : Promise.reject())
        .then(result => {
            const points = result.points.map(point => [point.latitude, point.longitude]);
            const { group } = DashLaneMap.route(map, points);
            map.fitBounds(group.getBounds().extend(driver ?? pickup), { padding: [48, 48] });
            setText('trip-map-distance', `${Number(result.distanceKm).toFixed(1)} km`);
            setText('trip-map-duration', `${Math.round(result.durationMin)} min drive`);
            setText('trip-map-source', result.estimated ? 'Estimated route' : 'Road route');
        })
        .catch(() => setText('trip-map-source', 'Route unavailable — showing stops only'));

    if (element.dataset.live !== 'true') return;
    async function refresh() {
        if (document.hidden) return;
        try {
            const response = await fetch(element.dataset.status, { cache: 'no-store' });
            if (!response.ok) return;
            const trip = await response.json();
            const position = trip.driverPosition ? [trip.driverPosition.latitude, trip.driverPosition.longitude] : null;
            if (!position) {
                if (carMarker) map.removeLayer(carMarker);
                carMarker = null;
                driver = null;
                setText('trip-map-driver', 'No recent location');
                return;
            }
            if (carMarker) carMarker.setLatLng(position); else carMarker = DashLaneMap.car(map, position);
            setText('trip-map-driver', 'Shown with the car icon');
            driver = position;
        } catch { /* Keep the last position while offline. */ }
    }
    setInterval(refresh, 15000);
})();
