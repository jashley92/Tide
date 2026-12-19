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
        const show = function () {
            const el = document.getElementById(id);
            if (el) el.scrollIntoView({ block: 'start' });
        };
        const watcher = new ResizeObserver(show);
        watcher.observe(document.body);
        const ends = ['wheel', 'touchstart', 'keydown', 'pointerdown'];
        const timer = setTimeout(function () { stop(); }, 4000);
        stop = function () {
            watcher.disconnect();
            clearTimeout(timer);
            ends.forEach(function (e) { removeEventListener(e, stop, true); });
            stop = null;
        };
        ends.forEach(function (e) { addEventListener(e, stop, { capture: true, passive: true }); });
        show();
    }

    window.tideHash = { follow: follow };
})();
