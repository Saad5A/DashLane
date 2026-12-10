/* Shared presentation layer. Route metrics and fares are always resolved by C#. */
(() => {
    'use strict';
    const form = document.querySelector('form[data-location-module]');
    if (!form) return;
    const driver = form.dataset.locationModule === 'driver', prefix = driver ? '' : 'Form.';
    const data = JSON.parse(document.getElementById(driver ? 'post-route-data' : 'ride-live-data').textContent);
    const field = name => form.elements.namedItem(prefix + name);
    const money = new Intl.NumberFormat('en-CA', { style: 'currency', currency: 'CAD' });
    const next = document.getElementById(driver ? 'route-continue' : 'ride-continue');
    const status = document.getElementById(driver ? 'route-map-status' : 'quote-status');
    const states = {}, stops = [];
    let activeSide = 'origin', route, version = 0, controller, line;
    const map = window.L ? L.map(driver ? 'post-map' : 'request-map', { scrollWheelZoom: false }).setView([43.59, -79.64], 10) : null;
    if (map) L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
        maxZoom: 19, attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>'
    }).addTo(map);
    const pins = {};
    function setText(id, text) { const node = document.getElementById(id); if (node) node.textContent = text; }
    function idField(side) { return field(driver ? (side === 'origin' ? 'OriginPlaceId' : 'DestinationPlaceId') : (side === 'origin' ? 'PickupId' : 'DestinationId')); }
    function sync(side) {
        const cap = side === 'origin' ? 'Origin' : 'Destination', value = states[side];
        field(cap + 'Address').value = value?.address || '';
        field(cap + 'Latitude').value = value?.latitude ?? '';
        field(cap + 'Longitude').value = value?.longitude ?? '';
        idField(side).value = value?.id || '';
        if (!map) return;
        if (pins[side]) { map.removeLayer(pins[side]); delete pins[side]; }
        if (value) {
            pins[side] = L.marker([value.latitude, value.longitude], { draggable: true, zIndexOffset: 1000,
                icon: L.divIcon({ className: 'location-pin location-pin--' + side, html: '<span>' + (side === 'origin' ? 'A' : 'B') + '</span>', iconSize: [30, 38], iconAnchor: [15, 36] }) }).addTo(map);
            pins[side].on('dragend', event => { const p = event.target.getLatLng(); reverse(side, p.lat, p.lng); });
        }
    }
    function choose(side, place) {
        states[side] = place; sync(side); activeSide = side === 'origin' ? 'destination' : 'origin'; refresh();
    }
    const reverseVersions = { origin: 0, destination: 0 };
    async function reverse(side, latitude, longitude) {
        const token = reverseVersions[side] = (reverseVersions[side] || 0) + 1;
        const basic = { address: `${latitude.toFixed(6)}, ${longitude.toFixed(6)}`, latitude, longitude };
        choose(side, basic);
        try {
            const params = new URLSearchParams({ latitude, longitude });
            let response = await fetch('/locations/search?' + params);
            let items = response.ok ? await response.json() : [];
            if (!items.length) { params.set('fallback', 'true'); response = await fetch('/locations/search?' + params); items = response.ok ? await response.json() : []; }
            if (reverseVersions[side] === token && states[side]?.latitude === latitude && states[side]?.longitude === longitude && items[0]) {
                // Preserve the user's exact pin, even if the geocoder returns a nearby feature centroid.
                choose(side, { ...items[0], latitude, longitude });
            }
        } catch { /* Coordinate label remains usable when reverse lookup is offline. */ }
    }
    function picker(input, onPick, onEdit, isOrigin = false) {
        const shell = input.closest('.location-field') || input.parentElement;
        shell.classList.add('location-field');
        input.setAttribute('role', 'combobox'); input.setAttribute('aria-autocomplete', 'list'); input.setAttribute('aria-expanded', 'false');
        const menu = document.createElement('div'); menu.className = 'location-results'; menu.hidden = true;
        menu.id = 'locations-' + Math.random().toString(36).slice(2); menu.setAttribute('role', 'listbox'); input.setAttribute('aria-controls', menu.id);
        document.body.append(menu);
        let timer, searchController, serial = 0, selected = -1, buttons = [];
        const close = () => { menu.hidden = true; input.setAttribute('aria-expanded', 'false'); input.removeAttribute('aria-activedescendant'); };
        const placeMenu = () => {
            if (menu.hidden) return;
            const box = input.getBoundingClientRect(), gap = 8;
            const below = window.innerHeight - box.bottom - gap, above = box.top - gap;
            const flip = below < 200 && above > below;
            menu.style.left = Math.max(8, box.left) + 'px';
            menu.style.width = Math.max(160, box.width) + 'px';
            menu.style.maxHeight = Math.min(330, Math.max(120, flip ? above : below)) + 'px';
            if (flip) { menu.style.top = 'auto'; menu.style.bottom = (window.innerHeight - box.top + gap) + 'px'; }
            else { menu.style.bottom = 'auto'; menu.style.top = (box.bottom + gap) + 'px'; }
        };
        const open = () => { menu.hidden = false; input.setAttribute('aria-expanded', 'true'); selected = -1; placeMenu(); };
        const add = (title, detail, action) => {
            const button = document.createElement('button'); button.type = 'button'; button.setAttribute('role', 'option'); button.tabIndex = -1;
            button.id = menu.id + '-' + buttons.length;
            const strong = document.createElement('strong'), small = document.createElement('small'); strong.textContent = title; small.textContent = detail;
            button.append(strong, small); button.addEventListener('mousedown', e => e.preventDefault());
            button.addEventListener('click', () => { ++serial; searchController?.abort(); close(); action(); });
            menu.append(button); buttons.push(button);
        };
        const note = text => { const node = document.createElement('small'); node.className = 'location-attribution'; node.textContent = text; menu.append(node); };
        const hubsFor = query => {
            const q = query.trim().toLowerCase();
            return data.places.map(p => ({ id: p.id, name: p.name, address: `${p.name}, ${p.address}`, context: p.address, latitude: p.latitude, longitude: p.longitude }))
                .filter(p => !q || `${p.name} ${p.address} ${p.context}`.toLowerCase().includes(q));
        };
        function render(query, remote = [], searching = false) {
            const q = (query || '').trim();
            const merged = []; const seen = new Set();
            for (const place of [...hubsFor(q), ...remote]) {
                const key = `${(place.latitude || 0).toFixed(4)}|${(place.longitude || 0).toFixed(4)}`;
                if (seen.has(key)) continue; seen.add(key); merged.push(place);
            }
            menu.replaceChildren(); buttons = []; open();
            if (isOrigin && !q) add('Use current location', 'Use your device location with your permission', () => {
                if (!navigator.geolocation) { status.textContent = 'Location is unavailable. Search an address instead.'; return; }
                navigator.geolocation.getCurrentPosition(p => reverse('origin', p.coords.latitude, p.coords.longitude), () => { status.textContent = 'Location permission denied or unavailable. Search an address instead.'; }, { timeout: 12000 });
            });
            if (!q) note('Type to search any address');
            merged.forEach(p => add(p.name || p.address, p.context || p.address, () => { input.value = p.address; onPick(p); }));
            if (searching) note('Searching addresses…');
            else if (q && !merged.length) add('No results', 'Try another address or choose a point on the map', () => input.focus());
            note('Address data © OpenStreetMap contributors');
            placeMenu();
        }
        async function search() {
            const query = input.value.trim(), current = ++serial;
            searchController?.abort(); searchController = new AbortController();
            if (query.length < 1) { render(''); return; }
            render(query, [], query.length >= 2);
            if (query.length < 2) return;
            try {
                const params = new URLSearchParams({ query });
                let response = await fetch('/locations/search?' + params, { signal: searchController.signal });
                if (!response.ok) throw Error('Search failed');
                let items = await response.json();
                if (current !== serial) return;
                if (!Array.isArray(items)) items = [];
                if (!items.length) {
                    params.set('fallback', 'true');
                    response = await fetch('/locations/search?' + params, { signal: searchController.signal });
                    items = response.ok ? await response.json() : [];
                    if (!Array.isArray(items)) items = [];
                }
                if (current !== serial) return;
                render(query, items, false);
            } catch (error) {
                if (error.name === 'AbortError' || current !== serial) return;
                render(query, [], false);
                if (!buttons.length) add('No results', 'Address search is unavailable. Try again or pick a point on the map', () => input.focus());
            }
        }
        input.addEventListener('focus', () => render(input.value));
        input.addEventListener('input', () => {
            ++serial; searchController?.abort(); clearTimeout(timer); onEdit();
            render(input.value, [], input.value.trim().length >= 2);
            timer = setTimeout(() => search(), 200);
        });
        input.addEventListener('keydown', event => {
            if (event.key === 'Escape') { ++serial; searchController?.abort(); close(); return; }
            if (menu.hidden) return;
            if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
                event.preventDefault(); if (!buttons.length) return;
                selected = (selected + (event.key === 'ArrowDown' ? 1 : -1) + buttons.length) % buttons.length;
                buttons.forEach((b, i) => b.setAttribute('aria-selected', String(i === selected)));
                input.setAttribute('aria-activedescendant', buttons[selected].id); buttons[selected].scrollIntoView({ block: 'nearest' });
            } else if (event.key === 'Enter') { event.preventDefault(); if (selected >= 0) buttons[selected].click(); else if (buttons.length) buttons[0].click(); }
        });
        const outside = event => {
            const t = event.target;
            if (shell.contains(t) || menu.contains(t)) return;
            if ([...(input.labels || [])].some(label => label.contains(t))) return;
            close();
        };
        document.addEventListener('pointerdown', outside);
        window.addEventListener('scroll', placeMenu, true);
        window.addEventListener('resize', placeMenu);
    }
    ['origin', 'destination'].forEach(side => {
        const cap = side === 'origin' ? 'Origin' : 'Destination', input = field(cap + 'Address');
        const lat = field(cap + 'Latitude').value, lon = field(cap + 'Longitude').value;
        states[side] = lat !== '' && lon !== '' ? { address: input.value, latitude: Number(lat), longitude: Number(lon), id: idField(side).value } : null;
        if (!states[side] && idField(side).value) {
            const p = data.places.find(p => p.id === idField(side).value);
            if (p) states[side] = { ...p, address: `${p.name}, ${p.address}` };
        }
        sync(side);
        input.addEventListener('focus', () => { activeSide = side; });
        picker(input, p => { ++reverseVersions[side]; choose(side, p); }, () => {
            ++reverseVersions[side]; states[side] = null;
            field(cap + 'Latitude').value = field(cap + 'Longitude').value = idField(side).value = '';
            if (pins[side]) { map?.removeLayer(pins[side]); delete pins[side]; }
            refresh();
        }, side === 'origin');
    });
    if (map) map.on('click', event => reverse(activeSide, event.latlng.lat, event.latlng.lng));
    let swap = document.getElementById('route-swap');
    if (!swap) { swap = document.createElement('button'); swap.type = 'button'; swap.className = 'location-swap'; swap.textContent = '⇅'; swap.setAttribute('aria-label', 'Swap pickup and destination'); form.querySelector('.ride-route-selector').append(swap); }
    swap.addEventListener('click', () => { reverseVersions.origin = (reverseVersions.origin || 0) + 1; reverseVersions.destination = (reverseVersions.destination || 0) + 1;
        [states.origin, states.destination] = [states.destination, states.origin]; sync('origin'); sync('destination'); refresh(); });
    function stopFields() { return stops.map(s => ({ address: s.input.value, placeId: s.place?.id || null, latitude: s.place?.latitude, longitude: s.place?.longitude, arrivalOffsetMin: Number(s.offset.value) })); }
    function addStop(initial) {
        if (stops.length >= 5) return;
        const fragment = document.getElementById('stop-template').content.cloneNode(true), row = fragment.querySelector('[data-stop-row]');
        const item = { row, input: row.querySelector('[data-stop-address]'), offset: row.querySelector('[data-stop-offset]'), place: null };
        if (initial) {
            item.input.value = initial.address; item.offset.value = initial.arrivalOffsetMin;
            const hub = data.places.find(p => p.id === initial.placeId);
            item.place = initial.latitude != null ? { id: initial.placeId, latitude: initial.latitude, longitude: initial.longitude } : hub;
        }
        picker(item.input, p => { item.place = p; refresh(); }, () => { item.place = null; refresh(); });
        row.querySelector('[data-stop-remove]').addEventListener('click', () => { row.remove(); stops.splice(stops.indexOf(item), 1); reindex(); refresh(); });
        for (const [selector, direction] of [['[data-stop-up]', -1], ['[data-stop-down]', 1]]) row.querySelector(selector).addEventListener('click', () => {
            const index = stops.indexOf(item), other = index + direction; if (other < 0 || other >= stops.length) return;
            [stops[index], stops[other]] = [stops[other], stops[index]]; reindex(); refresh();
        });
        item.offset.addEventListener('input', refresh); stops.push(item); reindex(); refresh();
    }
    function reindex() {
        const list = document.getElementById('stops-list');
        stops.forEach((s, i) => { list.append(s.row); s.row.querySelector('[data-stop-index]').textContent = i + 1; s.row.querySelector('[data-stop-up]').disabled = i === 0; s.row.querySelector('[data-stop-down]').disabled = i === stops.length - 1; });
        document.getElementById('add-stop').disabled = stops.length >= 5;
    }
    if (driver) { document.getElementById('add-stop').addEventListener('click', () => addStop()); (data.stops || []).forEach(addStop); }
    const tiers = driver ? [] : [...form.querySelectorAll('input[name="Form.Tier"]')];
    const wav = driver ? null : form.querySelector('input[name="Form.RequiresWheelchairAccess"][type="checkbox"]');
    function render() {
        next.disabled = true;
        setText('route-distance', route ? `${route.distanceKm} km` : '— km'); setText('route-duration', route ? `${route.durationMin} min` : '— min');
        status.textContent = route ? (route.estimated ? 'Estimated route: road routing unavailable. Fare uses a server-calculated distance estimate.' : 'Driving route ready. Price is checked again before booking.') : 'Choose an address and coordinates for every stop.';
        if (driver) {
            field('DistanceKm').value = route?.distanceKm || ''; field('DurationMin').value = route?.durationMin || '';
            setText('route-fare', route?.payout ? money.format(route.payout.estimatedPricePerSeat) : '—');
            setText('route-total', route?.payout ? money.format(route.payout.estimatedTotalEarnings) : '—');
            next.disabled = !route?.payout;
            const outline = document.getElementById('route-outline'); outline.replaceChildren();
            [states.origin?.address, ...stops.map(s => s.input.value), states.destination?.address].filter(Boolean).forEach(address => { const li = document.createElement('li'); li.textContent = address; outline.append(li); });
        } else {
            if (wav.checked) tiers.find(t => t.value === 'WheelchairAccessible').checked = true;
            tiers.forEach(t => {
                const fare = route?.fares.find(f => f.tier === t.value), card = t.closest('.ride-tier');
                t.disabled = (wav.checked && t.value !== 'WheelchairAccessible') || (!!fare && Number(field('Passengers').value) > fare.capacity);
                card.classList.toggle('is-disabled', t.disabled); card.setAttribute('aria-disabled', String(t.disabled));
                const badge = card.querySelector('.tier-disabled-reason'); badge.hidden = !t.disabled; badge.textContent = wav.checked ? 'Disabled — WAV required' : 'Not enough seats';
                card.querySelector('.ride-tier-price').textContent = fare ? money.format(fare.fare) : '—';
            });
            const selected = tiers.find(t => t.checked), fare = route?.fares.find(f => f.tier === selected?.value);
            const ready = !!fare && !selected.disabled && field('Passengers').checkValidity() && field('ScheduledLocal').checkValidity();
            field('ExpectedFare').value = ready ? fare.fare : ''; field('ExpectedSurge').value = ready ? fare.surgeMultiplier : '';
            field('DistanceKm').value = route?.distanceKm || ''; field('DurationMinutes').value = route?.durationMin || '';
            const riderPrice = field('RiderPrice');
            if (ready) riderPrice.max = fare.fare;
            else riderPrice.removeAttribute('max');
            setText('rider-price-maximum', ready ? money.format(fare.fare) : 'Choose a route');
            setText('selected-tier', selected?.closest('.ride-tier').querySelector('.ride-tier-name').textContent || 'Choose a tier');
            setText('selected-fare', ready ? money.format(fare.fare) : '—'); setText('selected-surge', fare ? `${fare.surgeMultiplier.toFixed(2)}×` : '—');
            setText('route-caption', states.origin && states.destination ? `${states.origin.address} → ${states.destination.address}` : ''); next.disabled = !ready;
        }
    }
    async function refresh() {
        const current = ++version; controller?.abort(); controller = new AbortController(); route = null; render();
        if (line && map) { map.removeLayer(line); line = null; }
        if (!states.origin || !states.destination || stops.some(s => !s.place || !s.input.value.trim())) return;
        const a = states.origin, b = states.destination;
        status.textContent = 'Calculating driving route and server fare…';
        try {
            const response = await fetch('/locations/preview', { method: 'POST', signal: controller.signal, headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ originId: a.id, destinationId: b.id, originAddress: a.address, destinationAddress: b.address,
                    originLatitude: a.latitude, originLongitude: a.longitude, destinationLatitude: b.latitude, destinationLongitude: b.longitude,
                    forDriver: driver, availableSeats: driver ? Number(field('AvailableSeats').value) : 1, stops: stopFields() }) });
            const result = await response.json(); if (current !== version) return;
            if (!response.ok) throw Error(result.message || 'Check addresses, coordinates and passenger capacity.');
            route = result; render();
            if (map) {
                const points = route.points.map(p => [p.latitude, p.longitude]);
                const style = route.estimated ? { dashArray: '2 10' } : {};
                line = L.featureGroup([
                    L.polyline(points, { color: '#ffffff', weight: 9, opacity: .95, lineCap: 'round', lineJoin: 'round', interactive: false }),
                    L.polyline(points, { color: '#1f1500', weight: 5, opacity: .9, lineCap: 'round', lineJoin: 'round', interactive: false, ...style })
                ]).addTo(map);
                map.fitBounds(line.getBounds(), { padding: [40, 40], maxZoom: 15 });
            }
        } catch (error) { if (current === version && error.name !== 'AbortError') { render(); status.textContent = error.message || 'Route preview unavailable. Try again.'; } }
    }
    form.addEventListener('change', event => {
        if (event.target.matches('.location-input, [name="Form.RiderPrice"]')) return;
        if (!driver && event.target.name === 'Form.Tier' && event.target.value === 'WheelchairAccessible') wav.checked = true;
        refresh();
    });
    field(driver ? 'AvailableSeats' : 'Passengers').addEventListener('input', refresh);
    form.addEventListener('submit', event => {
        if (!route || next.disabled) { event.preventDefault(); return; }
        if (driver) field('StopsJson').value = JSON.stringify(stopFields());
    });
    refresh();
})();
