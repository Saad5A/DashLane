/* Shared Leaflet helpers: calm basemap, road-following route with draw-in, A/B pins and a driver marker. */
(() => {
    'use strict';
    const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)').matches;

    function create(element, options = {}) {
        const map = L.map(element, {
            zoomControl: options.zoomControl ?? true, scrollWheelZoom: false, attributionControl: true,
            dragging: options.interactive ?? true, doubleClickZoom: options.interactive ?? true,
            touchZoom: options.interactive ?? true, keyboard: options.interactive ?? true,
            zoomSnap: options.zoomSnap ?? 1
        }).setView(options.center ?? [43.6, -79.55], options.zoom ?? 10);
        const esri = 'https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/';
        L.tileLayer(esri + 'World_Light_Gray_Base/MapServer/tile/{z}/{y}/{x}', {
            maxZoom: 16, className: 'map-base',
            attribution: 'Tiles &copy; Esri &mdash; Esri, HERE, Garmin, &copy; OpenStreetMap contributors'
        }).addTo(map);
        L.tileLayer(esri + 'World_Light_Gray_Reference/MapServer/tile/{z}/{y}/{x}', { maxZoom: 16, pane: 'shadowPane' }).addTo(map);
        map.attributionControl.setPrefix(false);
        const observer = new ResizeObserver(() => map.invalidateSize({ pan: false }));
        observer.observe(element);
        return map;
    }

    /** Draws a white-cased route. With animate, the stroke draws in once (explanatory, not repeated). */
    function route(map, points, { color = '#121110', weight = 5, animate = true, className = '' } = {}) {
        const casing = L.polyline(points, { color: '#ffffff', weight: weight + 4, opacity: .95, lineCap: 'round', lineJoin: 'round', interactive: false, className });
        const line = L.polyline(points, { color, weight, opacity: .92, lineCap: 'round', lineJoin: 'round', interactive: false, className });
        const group = L.featureGroup([casing, line]).addTo(map);
        if (animate && !reduceMotion) drawIn([casing, line]);
        return { group, line, casing };
    }

    function drawIn(layers) {
        for (const layer of layers) {
            const path = layer.getElement?.();
            if (!path?.getTotalLength) continue;
            const length = path.getTotalLength();
            path.style.strokeDasharray = `${length}`;
            path.style.strokeDashoffset = `${length}`;
            path.getBoundingClientRect();
            path.style.transition = 'stroke-dashoffset 1100ms cubic-bezier(0.77, 0, 0.175, 1)';
            path.style.strokeDashoffset = '0';
            path.addEventListener('transitionend', () => {
                path.style.strokeDasharray = path.style.strokeDashoffset = path.style.transition = '';
            }, { once: true });
        }
    }

    function pin(map, latlng, kind) {
        const label = kind === 'origin' ? 'A' : 'B';
        return L.marker(latlng, { zIndexOffset: 1000, keyboard: false, interactive: false,
            icon: L.divIcon({ className: `location-pin location-pin--${kind}`, html: `<span>${label}</span>`, iconSize: [30, 38], iconAnchor: [15, 36] })
        }).addTo(map);
    }

    function car(map, latlng) {
        return L.marker(latlng, { zIndexOffset: 2000, keyboard: false,
            icon: L.divIcon({ className: 'map-car', iconSize: [36, 36], iconAnchor: [18, 18],
                html: '<span><svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M19 17h2c.6 0 1-.4 1-1v-3c0-.9-.7-1.7-1.5-1.9C18.7 10.6 16 10 16 10s-1.3-1.4-2.2-2.3c-.5-.4-1.1-.7-1.8-.7H5c-.6 0-1.1.4-1.4.9l-1.4 2.9A3.7 3.7 0 0 0 2 12v4c0 .6.4 1 1 1h2"/><circle cx="7" cy="17" r="2"/><path d="M9 17h6"/><circle cx="17" cy="17" r="2"/></svg></span>' })
        }).addTo(map);
    }

    /** A small dot travelling along a drawn polyline (SVG animateMotion follows the path through zooms). */
    function traveller(polyline, seconds = 7) {
        const path = polyline.getElement?.();
        if (!path || reduceMotion) return null;
        const id = path.id || (path.id = 'route-' + Math.random().toString(36).slice(2));
        const ns = 'http://www.w3.org/2000/svg';
        const dot = document.createElementNS(ns, 'circle');
        dot.setAttribute('r', '5');
        dot.setAttribute('class', 'map-traveller');
        const motion = document.createElementNS(ns, 'animateMotion');
        motion.setAttribute('dur', `${seconds}s`);
        motion.setAttribute('repeatCount', 'indefinite');
        motion.setAttribute('calcMode', 'linear');
        const mpath = document.createElementNS(ns, 'mpath');
        mpath.setAttribute('href', `#${id}`);
        motion.append(mpath);
        dot.append(motion);
        path.parentNode.append(dot);
        return { remove: () => dot.remove() };
    }

    window.DashLaneMap = { create, route, pin, car, traveller, reduceMotion };
})();
