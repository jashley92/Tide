// Alt+Z presses the newest toast's Undo (ToastHost marks it data-toast-undo="newest", and says so to a screen reader),
// from wherever focus is, while that toast shows: a keyboard path to an Undo that would otherwise go in seconds. Alt
// with a letter isn't a single-character shortcut (WCAG 2.1.4), so the shortcuts switch doesn't turn it off, and none
// of the page's own keys use Alt. Matched by the key's place (e.code), since Option+Z on a Mac types another character.
document.addEventListener('keydown', function (e) {
    if (!e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || e.repeat || e.defaultPrevented) return;
    if (e.code !== 'KeyZ' && e.key !== 'z' && e.key !== 'Z') return;
    var undo = document.querySelector('.tide-toasts [data-toast-undo="newest"]');
    if (!undo) return;
    e.preventDefault();
    undo.click();
});

// Toasts sit above the bar at the window's foot (an article's or a page's save bar, the chosen actions), never over its
// buttons: --tide-toasts-up is the room from the foot to the bar's top (25-feedback.css). A bar scrolled far enough up
// (History open below it) leaves room for them under it, and they stay at the foot.
(function () {
    if (!window.MutationObserver) return;
    var root = document.documentElement, GAP = 32, up = 0;
    function place() {
        var host = document.querySelector('.tide-toasts');
        if (!host || !host.querySelector('.tide-toast')) return;
        var foot = root.clientHeight, room = host.offsetHeight + GAP, next = 0;
        document.querySelectorAll('.tide-sticky-save, .tide-savebar, .tide-selbar').forEach(function (bar) {
            var r = bar.getBoundingClientRect();
            if (r.height && r.top < foot && r.bottom > 0 && foot - r.bottom < room) next = Math.max(next, Math.ceil(foot - r.top));
        });
        if (next !== up) root.style.setProperty('--tide-toasts-up', (up = next) + 'px');
    }
    function start() { new MutationObserver(place).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['hidden'] }); }
    window.addEventListener('scroll', place, { passive: true, capture: true });
    window.addEventListener('resize', place);
    if (document.body) start(); else document.addEventListener('DOMContentLoaded', start);
})();
