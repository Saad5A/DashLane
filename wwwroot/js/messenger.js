/* Slide-over messenger: inbox, live trip chat, unread badge and toasts on every signed-in page. */
(() => {
    'use strict';
    const root = document.querySelector('[data-messenger]');
    if (!root) return;
    const $ = selector => root.querySelector(selector);
    const toggle = document.querySelector('[data-messenger-toggle]'), badge = document.querySelector('[data-messenger-badge]');
    const toasts = document.querySelector('[data-toasts]'), drawer = $('.dl-drawer');
    const list = $('[data-messenger-list]'), alerts = $('[data-messenger-alerts]');
    const log = $('[data-chat-log]'), form = $('[data-chat-form]'), input = $('[data-chat-input]'), sendButton = form.querySelector('button');
    const token = root.querySelector('[name="__RequestVerificationToken"]').value;
    const time = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' });
    const day = new Intl.DateTimeFormat(undefined, { weekday: 'short', month: 'short', day: 'numeric' });
    const SEEN_KEY = 'dl-chat-seen', baseTitle = document.title;
    const QUICK = {
        rider: ["I'm at the pickup spot.", 'On my way down now.', 'Running about 2 minutes late.', 'Where are you parked?'],
        driver: ["I'm on my way.", "I've arrived at the pickup.", 'Running about 2 minutes late.', 'Where exactly are you waiting?']
    };
    let inbox = [], chat = null, connection = null, started = Promise.resolve(), lastFocus = null, typingTimer, lastTypingSent = 0, pollTimer;

    /* ---------- unread bookkeeping ---------- */
    const seenMap = () => { try { return JSON.parse(localStorage.getItem(SEEN_KEY)) || {}; } catch { return {}; } };
    const isUnread = item => item.last && item.last.fromDriver !== item.viewerIsDriver && item.last.id > (seenMap()[item.tripId] || 0);
    const isViewing = tripId => !document.hidden && root.dataset.open === 'true' && chat?.tripId === tripId;
    function markSeen(tripId, id) {
        const map = seenMap();
        if (!id || (map[tripId] || 0) >= id) return;
        map[tripId] = id;
        localStorage.setItem(SEEN_KEY, JSON.stringify(map));
        renderBadge();
        renderInbox();
    }
    function renderBadge() {
        const unread = inbox.filter(isUnread).length;
        badge.textContent = unread > 9 ? '9+' : String(unread);
        badge.dataset.visible = unread > 0;
        toggle.setAttribute('aria-label', unread ? `Messages, ${unread} unread` : 'Messages');
        document.title = unread && document.hidden ? `(${unread}) ${baseTitle}` : baseTitle;
    }

    /* ---------- inbox ---------- */
    const el = (tag, className, text) => { const node = document.createElement(tag); if (className) node.className = className; if (text != null) node.textContent = text; return node; };
    const initial = name => (name || '?').trim().charAt(0).toUpperCase();
    function renderInbox() {
        if (!inbox.length) {
            list.replaceChildren(el('li', 'dl-inbox-empty', 'No active trip chats yet. A conversation opens here as soon as a driver accepts your ride.'));
        } else {
            list.replaceChildren(...inbox.map(item => {
                const li = el('li');
                const button = el('button', 'inbox-item' + (isUnread(item) ? ' is-unread' : ''));
                button.type = 'button';
                button.addEventListener('click', () => openChat(item.tripId));
                const body = el('span', 'inbox-body');
                body.append(el('strong', null, item.otherName), el('span', null, item.last
                    ? (item.last.fromDriver === item.viewerIsDriver ? 'You: ' : '') + item.last.text
                    : `Say hello to your ${item.viewerIsDriver ? 'rider' : 'driver'}`));
                button.append(el('span', 'inbox-avatar', initial(item.otherName)), body,
                    el('time', null, item.last ? time.format(new Date(item.last.createdUtc)) : ''));
                li.append(button);
                return li;
            }));
        }
        alerts.hidden = !('Notification' in window) || Notification.permission !== 'default';
    }
    async function loadInbox() {
        try {
            const response = await fetch('/api/rides/inbox', { cache: 'no-store' });
            if (response.ok) { inbox = await response.json(); renderInbox(); renderBadge(); }
        } catch { /* Keep the current inbox while offline. */ }
    }
    function upsertInbox(tripId, patch) {
        const item = inbox.find(entry => entry.tripId === tripId);
        if (item) Object.assign(item, patch); else inbox.unshift({ tripId, ...patch });
        inbox.sort((a, b) => (b.last ? Date.parse(b.last.createdUtc) : 0) - (a.last ? Date.parse(a.last.createdUtc) : 0));
        renderInbox();
        renderBadge();
    }

    /* ---------- drawer ---------- */
    function open(view = 'list') {
        if (root.dataset.open !== 'true') lastFocus = document.activeElement;
        root.dataset.view = view;
        root.dataset.open = 'true';
        toggle.setAttribute('aria-expanded', 'true');
        document.documentElement.classList.add('dl-messenger-open');
        if (view === 'list') { loadInbox(); setTimeout(() => drawer.focus({ preventScroll: true }), 50); }
    }
    function close() {
        root.dataset.open = 'false';
        toggle.setAttribute('aria-expanded', 'false');
        document.documentElement.classList.remove('dl-messenger-open');
        stopPolling();
        lastFocus?.focus?.({ preventScroll: true });
    }
    function back() {
        root.dataset.view = 'list';
        chat = null;
        stopPolling();
        loadInbox();
    }

    /* ---------- conversation ---------- */
    function status(text, live) {
        $('[data-chat-status]').textContent = text;
        $('[data-chat-dot]').classList.toggle('is-live', !!live);
    }
    function error(text) {
        const node = $('[data-chat-error]');
        node.hidden = !text;
        node.textContent = text || '';
    }
    function append(message, pending = false) {
        if (!chat) return null;
        if (message.id && chat.seen.has(message.id)) return null;
        if (message.id) chat.seen.add(message.id);
        const at = new Date(message.createdUtc);
        const dayLabel = day.format(at);
        if (dayLabel !== chat.lastDay) {
            chat.lastDay = dayLabel;
            log.append(el('li', 'chat-day', dayLabel === day.format(new Date()) ? 'Today' : dayLabel));
        }
        const mine = message.fromDriver === chat.viewerIsDriver;
        const item = el('li', 'chat-msg' + (mine ? ' is-mine' : '') + (message.id === 0 ? ' is-note' : '') + (pending ? ' is-pending' : ''));
        if (message.id) item.dataset.id = message.id;
        const stamp = el('time', null, (message.id === 0 ? 'Pickup note · ' : '') + time.format(at));
        item.append(el('p', null, message.text), stamp);
        log.append(item);
        log.scrollTop = log.scrollHeight;
        return item;
    }
    function renderThread(thread) {
        chat.viewerIsDriver = thread.viewerIsDriver;
        chat.otherName = thread.otherName;
        chat.open = thread.isOpen;
        $('[data-chat-name]').textContent = thread.otherName;
        $('[data-chat-avatar]').textContent = initial(thread.otherName);
        input.placeholder = `Message ${thread.otherName.replace(/\.$/, '')}…`;
        log.replaceChildren(); chat.seen.clear(); chat.lastDay = '';
        if (!thread.messages.length) log.append(el('li', 'chat-hello', `Say hello to ${thread.otherName.replace(/\.$/, '')}. Messages arrive instantly.`));
        thread.messages.forEach(message => append(message));
        form.hidden = !thread.isOpen;
        $('[data-chat-closed]').hidden = thread.isOpen;
        const quick = $('[data-chat-quick]');
        quick.hidden = !thread.isOpen;
        quick.replaceChildren(...QUICK[thread.viewerIsDriver ? 'driver' : 'rider'].map(text => {
            const button = el('button', null, text);
            button.type = 'button';
            button.addEventListener('click', () => send(text));
            return button;
        }));
        const last = thread.messages.at(-1);
        upsertInbox(thread.tripId, { otherName: thread.otherName, viewerIsDriver: thread.viewerIsDriver, last: last && last.id ? last : inbox.find(i => i.tripId === thread.tripId)?.last ?? null });
        markLatestSeen();
    }
    function markLatestSeen() {
        if (!chat || document.hidden) return;
        const ids = [...log.querySelectorAll('.chat-msg:not(.is-mine)[data-id]')].map(li => Number(li.dataset.id));
        if (!ids.length) return;
        const last = Math.max(...ids);
        markSeen(chat.tripId, last);
        if (connection?.state === 'Connected') connection.invoke('Seen', chat.tripId, last).catch(() => { });
    }

    async function openChat(tripId) {
        if (!tripId) return;
        const known = inbox.find(item => item.tripId === tripId);
        chat = { tripId, seen: new Set(), lastDay: '', viewerIsDriver: known?.viewerIsDriver ?? false, otherName: known?.otherName ?? '' };
        $('[data-chat-name]').textContent = known?.otherName ?? 'Loading…';
        $('[data-chat-avatar]').textContent = initial(known?.otherName);
        $('[data-chat-trip-link]').href = `/Rides/Status/${tripId}`;
        $('[data-chat-typing]').hidden = true;
        log.replaceChildren(el('li', 'chat-hello', 'Loading conversation…'));
        error('');
        open('chat');
        setTimeout(() => input.focus({ preventScroll: true }), 320);
        await started;
        if (chat?.tripId !== tripId) return;
        try {
            let thread;
            if (connection?.state === 'Connected') {
                thread = await connection.invoke('Join', tripId);
                status('Online · messages arrive instantly', true);
            } else {
                const response = await fetch(`/api/rides/${tripId}/messages`, { cache: 'no-store' });
                if (!response.ok) throw new Error('This conversation is unavailable.');
                thread = await response.json();
                startPolling();
            }
            if (chat?.tripId !== tripId) return;
            renderThread(thread);
            if (!thread.isOpen) status('Chat closed', false);
        } catch (e) {
            log.replaceChildren(el('li', 'chat-hello', (e.message || '').replace(/^.*HubException: /, '') || 'This conversation is unavailable.'));
            status('Unavailable', false);
            form.hidden = true;
        }
    }

    async function send(text) {
        text = text.trim();
        if (!text || !chat?.open) return;
        error('');
        log.querySelector('.chat-hello')?.remove();
        const tripId = chat.tripId;
        const optimistic = append({ id: null, fromDriver: chat.viewerIsDriver, text, createdUtc: new Date().toISOString() }, true);
        try {
            let message;
            if (connection?.state === 'Connected') {
                message = await connection.invoke('Send', tripId, text);
            } else {
                const response = await fetch(`/api/rides/${tripId}/chat`, {
                    method: 'POST', headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
                    body: JSON.stringify({ text })
                });
                const body = await response.json().catch(() => ({}));
                if (!response.ok) throw new Error(body.message || 'Message not sent.');
                message = body;
            }
            optimistic?.remove();
            append(message);
            upsertInbox(tripId, { last: message });
        } catch (e) {
            optimistic?.classList.replace('is-pending', 'is-failed');
            if (optimistic) optimistic.querySelector('time').textContent = 'Not sent';
            error((e.message || '').replace(/^.*HubException: /, '') || 'Message not sent. Check your connection.');
        }
    }

    function startPolling() {
        if (pollTimer) return;
        status('Reconnecting… messages still sync', false);
        pollTimer = setInterval(async () => {
            if (!chat) return;
            try {
                const response = await fetch(`/api/rides/${chat.tripId}/messages`, { cache: 'no-store' });
                if (!response.ok) return;
                const thread = await response.json();
                thread.messages.forEach(message => append(message));
                markLatestSeen();
            } catch { /* Retry on the next tick. */ }
        }, 5000);
    }
    function stopPolling() { clearInterval(pollTimer); pollTimer = null; }

    /* ---------- toasts ---------- */
    function toast({ tripId, senderName, message }) {
        const node = el('button', 'dl-toast');
        node.type = 'button';
        node.setAttribute('role', 'status');
        const body = el('span', 'dl-toast-body');
        body.append(el('strong', null, senderName), el('span', null, message.text));
        node.append(el('span', 'inbox-avatar', initial(senderName)), body, el('span', 'dl-toast-action', 'Reply'));
        toasts.prepend(node);
        requestAnimationFrame(() => requestAnimationFrame(() => node.dataset.mounted = 'true'));
        let remaining = 6000, started = Date.now(), timer;
        const dismiss = () => {
            clearTimeout(timer);
            node.dataset.mounted = 'false';
            setTimeout(() => node.remove(), 220);
        };
        const start = () => { started = Date.now(); timer = setTimeout(dismiss, remaining); };
        const pause = () => { clearTimeout(timer); remaining -= Date.now() - started; };
        node.addEventListener('click', () => { dismiss(); openChat(tripId); });
        node.addEventListener('mouseenter', pause);
        node.addEventListener('mouseleave', start);
        start();
        [...toasts.children].slice(3).forEach(old => old.remove());
    }

    /* ---------- live connection ---------- */
    function onNotify(payload) {
        upsertInbox(payload.tripId, { otherName: payload.senderName, viewerIsDriver: !payload.message.fromDriver, last: payload.message });
        if (isViewing(payload.tripId)) { markSeen(payload.tripId, payload.message.id); return; }
        toast(payload);
        if (document.hidden && 'Notification' in window && Notification.permission === 'granted') {
            const desktop = new Notification(payload.senderName, { body: payload.message.text, tag: `trip-${payload.tripId}` });
            desktop.onclick = () => { window.focus(); openChat(payload.tripId); };
        }
    }
    if (window.signalR) {
        connection = new signalR.HubConnectionBuilder().withUrl(root.dataset.hub)
            .withAutomaticReconnect([0, 2000, 5000, 10000, 30000]).build();
        connection.on('notify', onNotify);
        connection.on('message', (tripId, message) => {
            if (chat?.tripId !== tripId) return;
            if (message.fromDriver !== chat.viewerIsDriver) $('[data-chat-typing]').hidden = true;
            log.querySelector('.chat-hello')?.remove();
            append(message);
            if (isViewing(tripId)) markLatestSeen();
        });
        connection.on('typing', tripId => {
            if (chat?.tripId !== tripId) return;
            $('[data-chat-typing-text]').textContent = `${chat.otherName.replace(/\.$/, '')} is typing`;
            $('[data-chat-typing]').hidden = false;
            clearTimeout(typingTimer);
            typingTimer = setTimeout(() => { $('[data-chat-typing]').hidden = true; }, 3500);
        });
        connection.on('seen', (tripId, _, lastId) => {
            if (chat?.tripId !== tripId) return;
            log.querySelectorAll('.chat-seen').forEach(node => node.remove());
            const target = [...log.querySelectorAll('.chat-msg.is-mine[data-id]')].filter(li => Number(li.dataset.id) <= lastId).at(-1);
            target?.append(el('span', 'chat-meta chat-seen', 'Seen'));
        });
        connection.onreconnecting(() => chat && status('Reconnecting…', false));
        connection.onreconnected(async () => { loadInbox(); if (chat) { stopPolling(); const id = chat.tripId; chat = null; openChat(id); } });
        connection.onclose(() => chat && startPolling());
        started = connection.start().catch(() => { });
    }

    /* ---------- wiring ---------- */
    toggle.addEventListener('click', () => root.dataset.open === 'true' ? close() : open('list'));
    root.querySelectorAll('[data-messenger-close]').forEach(node => node.addEventListener('click', close));
    $('[data-messenger-back]').addEventListener('click', back);
    alerts.querySelector('button').addEventListener('click', async () => { await Notification.requestPermission(); renderInbox(); });
    document.addEventListener('click', event => {
        const trigger = event.target.closest('[data-open-chat]');
        if (!trigger || !trigger.dataset.openChat) return;
        event.preventDefault();
        openChat(trigger.dataset.openChat);
    });
    document.addEventListener('keydown', event => {
        if (event.key !== 'Escape' || root.dataset.open !== 'true') return;
        if (root.dataset.view === 'chat' && inbox.length > 1) back(); else close();
    });
    form.addEventListener('submit', event => {
        event.preventDefault();
        const text = input.value;
        input.value = '';
        autosize();
        send(text);
    });
    function autosize() {
        input.style.height = 'auto';
        input.style.height = Math.min(input.scrollHeight, 140) + 'px';
        sendButton.disabled = !input.value.trim();
    }
    input.addEventListener('keydown', event => {
        if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) { event.preventDefault(); form.requestSubmit(); }
    });
    input.addEventListener('input', () => {
        autosize();
        if (chat && connection?.state === 'Connected' && Date.now() - lastTypingSent > 2000 && input.value.trim()) {
            lastTypingSent = Date.now();
            connection.invoke('Typing', chat.tripId).catch(() => { });
        }
    });
    document.addEventListener('visibilitychange', () => { if (!document.hidden) { markLatestSeen(); renderBadge(); } });
    window.addEventListener('storage', event => { if (event.key === SEEN_KEY) { renderBadge(); renderInbox(); } });

    loadInbox();
    const pageTrip = document.querySelector('[data-chat-trip]')?.dataset.chatTrip;
    if (pageTrip && location.hash === '#chat') setTimeout(() => openChat(pageTrip), 400);
})();
