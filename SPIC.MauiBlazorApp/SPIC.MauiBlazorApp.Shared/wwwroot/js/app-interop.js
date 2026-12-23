// Shared JS interop used by both hosts (MAUI index.html and Web App.razor).
// Keep this file the single copy: the two host pages used to carry identical
// inline versions of everything below.

// ---------------------------------------------------------------------------
// Checkbox indeterminate state (PublicityForm's "Select All" header checkbox,
// Request Items table) - .indeterminate is a DOM property, not an HTML
// attribute, so it can't be set via a plain Razor bool attribute/@bind.
// ---------------------------------------------------------------------------
window.setIndeterminate = (el, value) => {
    if (el) el.indeterminate = value;
};

// ---------------------------------------------------------------------------
// Digits-only text input (GuestDetails Phone Number) - a plain Razor
// value="@field" + @oninput="Handler" round-trip is NOT enough to strip
// invalid characters as the user types: Blazor's diff only re-writes the
// DOM "value" when the render tree's value differs from what Blazor itself
// last rendered, but the browser already mutated the real input's value the
// moment the keystroke/paste landed. If the sanitized result equals a value
// Blazor already believes is current (common after the FIRST invalid
// keystroke, before any re-render happens), the diff sees "no change" and
// never touches the DOM again - so the invalid character the user just
// typed is still sitting in the visible textbox even though the C# model
// is "clean". Writing directly to el.value here bypasses that diff
// entirely, so the fix is immediate and reliable regardless of Blazor's
// render timing.
// Plain digits are kept in typed order, capped at maxLen, with the caret
// repositioned so mid-string edits/backspace feel normal (same number of
// digits before the caret are kept before it). A leading "+" (an
// international dialling prefix, e.g. "+91 98765 43210") is handled
// differently: the prefix digits are NOT part of the subscriber's number,
// so keeping the first maxLen digits would silently keep part of the
// country code instead - the LAST maxLen digits are kept instead, which is
// the real local number regardless of the prefix's length.
// ---------------------------------------------------------------------------
window.sanitizeDigitsInput = (el, maxLen) => {
    if (!el) return '';
    var raw = el.value || '';
    var hasIntlPrefix = /^\s*\+/.test(raw);
    var digitsOnly = raw.replace(/[^0-9]/g, '');
    var sanitized, caret;
    if (hasIntlPrefix && digitsOnly.length > maxLen) {
        sanitized = digitsOnly.slice(-maxLen);
        caret = sanitized.length;
    } else {
        var caretInRaw = el.selectionStart != null ? el.selectionStart : raw.length;
        var digitsBeforeCaret = raw.slice(0, caretInRaw).replace(/[^0-9]/g, '').length;
        sanitized = digitsOnly.slice(0, maxLen);
        caret = Math.min(digitsBeforeCaret, sanitized.length);
    }
    if (el.value !== sanitized) {
        el.value = sanitized;
        try { el.setSelectionRange(caret, caret); } catch (e) { /* input type doesn't support selection */ }
    }
    return sanitized;
};

// ---------------------------------------------------------------------------
// Notification sound (Publicity live unread badge, MainLayout) - a short two-tone
// chime synthesized with the Web Audio API, so no binary audio asset needs to
// ship in the repo. Browsers block audio before the user has interacted with
// the page at all ("autoplay restrictions") - AudioContext construction or
// .resume() throws/stays suspended in that case, so this always no-ops quietly
// (caller sees a resolved promise either way) rather than throwing into Blazor.
// The mute flag is persisted in localStorage so it survives reloads without
// needing a server round trip for a pure client-side preference.
// ---------------------------------------------------------------------------
window.pubNotifySound = {
    play: function () {
        try {
            var Ctx = window.AudioContext || window.webkitAudioContext;
            if (!Ctx) return;
            var ctx = new Ctx();
            if (ctx.state === 'suspended') {
                ctx.resume().catch(function () { });
            }
            var now = ctx.currentTime;
            [660, 880].forEach(function (freq, i) {
                var osc = ctx.createOscillator();
                var gain = ctx.createGain();
                osc.type = 'sine';
                osc.frequency.value = freq;
                var start = now + i * 0.12;
                gain.gain.setValueAtTime(0.0001, start);
                gain.gain.exponentialRampToValueAtTime(0.12, start + 0.015);
                gain.gain.exponentialRampToValueAtTime(0.0001, start + 0.16);
                osc.connect(gain).connect(ctx.destination);
                osc.start(start);
                osc.stop(start + 0.18);
            });
            setTimeout(function () { ctx.close().catch(function () { }); }, 500);
        } catch (e) { /* autoplay blocked or unsupported - visual badge still shows */ }
    },
    isMuted: function () {
        try { return localStorage.getItem('pub-notify-muted') === '1'; } catch (e) { return false; }
    },
    setMuted: function (muted) {
        try { localStorage.setItem('pub-notify-muted', muted ? '1' : '0'); } catch (e) { }
    }
};

// ---------------------------------------------------------------------------
// Leaflet map helpers (Logistics, LogisticsMaster, Register, SubDealerRegistration)
// ---------------------------------------------------------------------------
var mapInstances = {};
var dotNetRefs = {};

window.initLeafletMap = (elementId, dotNetRef) => {
    dotNetRefs[elementId] = dotNetRef;

    if (!mapInstances[elementId]) {
        // Default view: centre of India.
        mapInstances[elementId] = L.map(elementId).setView([20.5937, 78.9629], 5);
        L.tileLayer('https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png', {
            attribution: '© OpenStreetMap'
        }).addTo(mapInstances[elementId]);

        mapInstances[elementId].on('click', function (e) {
            var lat = e.latlng.lat;
            var lng = e.latlng.lng;

            if (mapInstances[elementId].marker) {
                mapInstances[elementId].marker.setLatLng([lat, lng]);
            } else {
                mapInstances[elementId].marker = L.marker([lat, lng]).addTo(mapInstances[elementId]);
            }

            if (dotNetRefs[elementId]) {
                dotNetRefs[elementId].invokeMethodAsync('UpdateLocationFromMap', lat, lng);
            }
        });
    }
};

window.updateLeafletMap = (elementId, lat, lng) => {
    if (mapInstances[elementId]) {
        var map = mapInstances[elementId];
        map.setView([lat, lng], 15);

        if (map.marker) {
            map.marker.setLatLng([lat, lng]);
        } else {
            map.marker = L.marker([lat, lng]).addTo(map);
        }
    }
};

// ---------------------------------------------------------------------------
// File download / open helpers
// ---------------------------------------------------------------------------
window.downloadFileFromBytes = (fileName, contentType, base64Data) => {
    const link = document.createElement('a');
    link.download = fileName;
    link.href = `data:${contentType};base64,${base64Data}`;
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
};

function base64ToBlob(base64Data, contentType) {
    const byteCharacters = atob(base64Data);
    const byteNumbers = new Array(byteCharacters.length);
    for (let i = 0; i < byteCharacters.length; i++) {
        byteNumbers[i] = byteCharacters.charCodeAt(i);
    }
    return new Blob([new Uint8Array(byteNumbers)], { type: contentType || 'application/octet-stream' });
}

window.openPdfInNewWindow = (base64Data) => {
    const url = URL.createObjectURL(base64ToBlob(base64Data, 'application/pdf'));
    window.open(url, '_blank');
    setTimeout(() => URL.revokeObjectURL(url), 30000);
};

// Same as openPdfInNewWindow but for any content type (used to view an ID proof
// document, PDF or image, without needing a token-in-URL for the new tab).
window.openFileInNewWindow = (base64Data, contentType) => {
    const url = URL.createObjectURL(base64ToBlob(base64Data, contentType));
    window.open(url, '_blank');
    setTimeout(() => URL.revokeObjectURL(url), 30000);
};

// ---------------------------------------------------------------------------
// Layout helpers (moved out of MainLayout.razor / NavMenu.razor: Blazor never
// executes <script> elements that are part of a component's markup)
// ---------------------------------------------------------------------------
window.spic = window.spic || {};

// Close a Bootstrap offcanvas (e.g. #mobileSidebar) automatically when a real
// nav link inside it is clicked - without touching Blazor's navigation at all.
// Two earlier approaches didn't work:
//   - data-bs-dismiss="offcanvas" on the links: Bootstrap's dismiss handler
//     calls event.preventDefault(), and Blazor's click-interception bails out
//     of its SPA navigation whenever event.defaultPrevented is already true,
//     so the sidebar closed but the page never changed.
//   - NavigationManager.LocationChanged + JS interop from C#: depends on
//     Blazor Server's event-dispatch timing and never reliably fired.
// This listener never calls preventDefault, so Blazor's own click-interception
// still runs normally and this doesn't depend on any C#/circuit round-trip.
// Idempotent: binding twice (e.g. across soft navigations) is a no-op.
window.spic.initMobileSidebarAutoClose = function (elementId) {
    try {
        var el = document.getElementById(elementId);
        if (!el || el.__spicAutoCloseBound) return;
        el.__spicAutoCloseBound = true;

        el.addEventListener('click', function (event) {
            var link = event.target.closest('a');
            if (!link) return;

            var href = link.getAttribute('href') || '';
            // The expand/collapse section headers (Schemes, Settings, ...) use
            // href="javascript:void(0);" - only real nav links close the sidebar.
            if (!href || href.indexOf('javascript:') === 0) return;

            if (!window.bootstrap || !window.bootstrap.Offcanvas) return;
            window.bootstrap.Offcanvas.getOrCreateInstance(el).hide();
        });
    } catch (e) {
        // bootstrap unavailable: nothing to bind
    }
};

// Move the user profile menu into document.body on small viewports so it is
// independent from the offcanvas/sidebar stacking context.
window.spic.reparentUserMenu = function (menuId, open) {
    try {
        var menu = document.getElementById(menuId);
        if (!menu) return;

        if (open && window.innerWidth <= 768) {
            if (!menu.__originalParent) {
                menu.__originalParent = menu.parentNode;
                menu.__originalNext = menu.nextSibling;
            }
            document.body.appendChild(menu);
            menu.style.position = 'fixed';
            menu.style.top = '62px';
            menu.style.right = '8px';
            menu.style.left = 'auto';
            menu.style.bottom = 'auto';
            menu.style.width = 'min(340px, calc(100vw - 16px))';
            menu.style.maxHeight = 'calc(100vh - 72px)';
            menu.style.overflowY = 'auto';
        } else {
            if (menu.__originalParent) {
                if (menu.__originalNext) menu.__originalParent.insertBefore(menu, menu.__originalNext);
                else menu.__originalParent.appendChild(menu);
            }
            ['position', 'top', 'right', 'left', 'bottom', 'width', 'maxHeight', 'overflowY']
                .forEach(function (p) { menu.style[p] = ''; });
        }
    } catch (e) {
        // swallow errors
    }
};

window.navSearch = {
    scrollToMatch: function () {
        var match = document.querySelector('.search-match');
        if (match) match.scrollIntoView({ behavior: 'smooth', block: 'center' });
    },
    clickMatch: function () {
        var match = document.querySelector('.search-match');
        if (match) match.click();
    }
};

// scrollIntoView walks up nested scroll containers itself (same reason navSearch.scrollToMatch
// above doesn't need to special-case desktop vs phone scroll containers), so this works regardless
// of which ancestor actually scrolls.
window.scrollToElementId = function (id) {
    var el = document.getElementById(id);
    if (el) el.scrollIntoView({ behavior: 'smooth', block: 'start' });
};

// Blazor does not reset scroll position on navigation, so a new page would open at the
// previous page's scroll offset. Which element actually scrolls depends on the screen size:
//   desktop/tablet - .main-content (MainLayout) is the scroll container;
//   phone          - the page itself scrolls, and because Login.css (loaded globally) gives
//                    html AND body overflow-y:auto with height:100%, it is <body> that scrolls,
//                    which window.scrollTo() does not reach.
// So every candidate is reset.
window.scrollPageToTop = function () {
    var targets = [
        document.querySelector('.main-content'),
        document.querySelector('.content-wrap'),
        document.querySelector('.app-shell'),
        document.body,
        document.documentElement,
        document.scrollingElement
    ];
    targets.forEach(function (el) {
        if (el && el.scrollTop !== 0) el.scrollTop = 0;
    });
    window.scrollTo(0, 0);
};

// Share a title / text / url through the platform share sheet. Returns
// "shared" | "cancelled" | "copied" (clipboard fallback) | "none". The MAUI host
// (wwwroot/maui-interop.js) replaces this with the native share sheet.
window.spic.share = async function (title, text, url) {
    var data = {};
    if (title) data.title = title;
    if (text) data.text = text;
    if (url) data.url = url;
    if (navigator.share && (!navigator.canShare || navigator.canShare(data))) {
        try { await navigator.share(data); return "shared"; }
        catch (e) { if (e && e.name === "AbortError") return "cancelled"; }
    }
    var fallback = [text, url].filter(Boolean).join("\n");
    try {
        if (navigator.clipboard && fallback) { await navigator.clipboard.writeText(fallback); return "copied"; }
    } catch (e) { /* no clipboard permission */ }
    return "none";
};

// ---------------------------------------------------------------------------
// Error telemetry (docs/metrics-telemetry-plan.md row 8). window errors and unhandled
// promise rejections are queued (max 20) until ClientTelemetry calls attach(dotnetRef),
// then sent to ReportJsError. Blazor's own reconnect chatter and empty "Script error."
// messages are ignored. Nothing here may throw.
// ---------------------------------------------------------------------------
window.spic.telemetry = (function () {
    var ref = null;
    var queue = [];

    function isNoise(msg) {
        if (!msg) return true;
        var m = String(msg);
        if (m === 'Script error.' || m === 'Script error') return true;
        return /websocket|connection (was )?(closed|disconnected|lost)|disconnected|reconnect|circuit/i.test(m);
    }

    function send(item) {
        try {
            ref.invokeMethodAsync('ReportJsError', item[0], item[1], item[2], item[3])
                .catch(function () { });
        } catch (e) { /* circuit gone */ }
    }

    function report(msg, src, stack, url) {
        try {
            if (isNoise(msg)) return;
            var item = [String(msg).slice(0, 2000), src ? String(src).slice(0, 300) : null,
                stack ? String(stack).slice(0, 8000) : null, url || location.href];
            if (ref) send(item);
            else if (queue.length < 20) queue.push(item);
        } catch (e) { /* never throw from the error hook */ }
    }

    window.addEventListener('error', function (e) {
        try {
            if (!e || (!e.message && !e.error)) return;   // resource load errors carry neither
            var src = e.filename ? e.filename + ':' + (e.lineno || 0) + ':' + (e.colno || 0) : null;
            report(e.message || (e.error && e.error.message), src, e.error && e.error.stack, location.href);
        } catch (x) { }
    });

    window.addEventListener('unhandledrejection', function (e) {
        try {
            var r = e ? e.reason : null;
            var msg = r && r.message ? r.message : (typeof r === 'string' ? r : (r ? String(r) : ''));
            report(msg, 'unhandledrejection', r && r.stack, location.href);
        } catch (x) { }
    });

    return {
        attach: function (dotnetRef) {
            ref = dotnetRef;
            var pending = queue;
            queue = [];
            pending.forEach(send);
        },
        report: report
    };
})();

// ---------------------------------------------------------------------------
// Viewport watcher: tells a component whether the viewport is phone width
// (<= 767.98px, the shell's phone breakpoint) now and whenever that changes,
// so pages that swap phone/desktop markup never get stuck in the wrong mode.
// ---------------------------------------------------------------------------
window.spicViewport = (function () {
    var watchers = {};
    var nextId = 1;
    var query = '(max-width: 767.98px)';

    return {
        watchPhone: function (dotNetRef, method) {
            var mq = window.matchMedia(query);
            var id = nextId++;
            var last = mq.matches;
            var frame = 0;

            // Only report real changes; the resize listener is a backup for environments
            // where the MediaQueryList change event is missed (e.g. DevTools device toggle).
            var check = function () {
                frame = 0;
                var now = mq.matches;
                if (now === last) return;
                last = now;
                dotNetRef.invokeMethodAsync(method, now).catch(function (err) {
                    console.warn('[spicViewport] ' + method + ' failed', err);
                });
            };
            var onResize = function () {
                if (!frame) frame = requestAnimationFrame(check);
            };

            if (mq.addEventListener) mq.addEventListener('change', check);
            else mq.addListener(check);
            window.addEventListener('resize', onResize);

            watchers[id] = { mq: mq, check: check, onResize: onResize };
            return { id: id, isPhone: last };
        },

        unwatch: function (id) {
            var w = watchers[id];
            if (!w) return;
            if (w.mq.removeEventListener) w.mq.removeEventListener('change', w.check);
            else w.mq.removeListener(w.check);
            window.removeEventListener('resize', w.onResize);
            delete watchers[id];
        }
    };
})();
