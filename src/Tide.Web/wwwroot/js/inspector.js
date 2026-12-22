// An administration page's list beside an inspector (ListInspector), as another item is chosen. CSP-safe: an external
// file. The inspector's name takes focus, scrolled into view; but where the page has one pane and the inspector is drawn
// under the whole list (Back to the list), the list was asked for, so its title does. An address with an #anchor of its
// own (a setting searched for) says where in the item to be: hash.js goes there, so the name doesn't scroll the page.
window.tideInspector = {
    focus: function (name) {
        if (location.hash) { name.focus({ preventScroll: true }); return; }
        const frame = name.closest('.tide-li');
        const list = frame && frame.querySelector('.tide-li-list');
        // A list left out of the page (an item shown alone) has no boxes.
        const under = list && list.getClientRects().length > 0
            && name.getBoundingClientRect().top >= list.getBoundingClientRect().bottom;
        (under && list.querySelector('.tide-li-title') || name).focus();
    }
};
