// Keeps what the address's #anchor names in view while the page above it is still loading. A page that loads its data
// after it's drawn (an admin page's sections below a list or a report) grows above the anchor the browser scrolled to,
// leaving it out of view; for a few seconds, each time the page's height changes, the anchor is brought back to the top.
// Scrolling, a click or a key ends it at once, so it never fights the person.
(function () {
    'use strict';

    let stop = null;

    function follow() {
        if (stop) stop();
        const id = decodeURIComponent(location.hash.slice(1));
        if (!id) return;
        let marked = null, control = null;
        const show = function () {
            const el = document.getElementById(id);
            if (!el) return;
            el.scrollIntoView({ block: 'start' });
            if (el !== marked) control = mark(marked = el);
        };
        // The new page's heading takes focus as it's drawn (FocusOnNavigate), or the name of the item the setting is in
        // (inspector.js): the setting keeps it.
        const keep = function (e) {
            if (control && control !== e.target && e.target.matches('h1, .tide-li-inspect-name')) control.focus({ preventScroll: true });
        };
        const watcher = new ResizeObserver(show);
        watcher.observe(document.body);
        const ends = ['wheel', 'touchstart', 'keydown', 'pointerdown'];
        const timer = setTimeout(function () { stop(); }, 4000);
        stop = function () {
            watcher.disconnect();
            clearTimeout(timer);
            ends.forEach(function (e) { removeEventListener(e, stop, true); });
            removeEventListener('focusin', keep, true);
            stop = null;
        };
        ends.forEach(function (e) { addEventListener(e, stop, { capture: true, passive: true }); });
        addEventListener('focusin', keep, true);
        show();
    }

    // A setting's row (an administration page's) is marked, among rows that look alike, and its first control takes focus,
    // so what was searched for can be changed at once; returns that control. The last row marked loses its mark.
    function mark(el) {
        document.querySelectorAll('.tide-found').forEach(function (e) { e.classList.remove('tide-found'); });
        if (!el || !el.classList.contains('tide-setrow')) return null;
        el.classList.add('tide-found');
        const control = el.querySelector('input:not([type=hidden]), select, textarea');
        if (control) control.focus({ preventScroll: true });
        return control;
    }

    // A link to a setting on the administration page that's open changes only the address's #anchor: the page isn't
    // drawn again (so its layout doesn't follow it), and the browser's own jump neither marks the row nor keeps it in
    // view while the page loads. Blazor goes there with pushState, followed here.
    const push = history.pushState;
    history.pushState = function () {
        const r = push.apply(this, arguments);
        if (location.hash && document.querySelector('.tide-admin')) follow();
        return r;
    };

    window.tideHash = { follow: follow };
})();
