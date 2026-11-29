// Browser helpers for the Quasar dashboard and its native controls.
//
// This is a classic browser script with no framework and no build step. Blazor
// owns the render tree and the component state. For dialogs this file:
//   1. opens and closes the native <dialog> element,
//   2. applies modal or modeless behavior,
//   3. adds optional pointer/keyboard dragging for modeless dialogs,
//   4. adds optional pointer/keyboard resizing from the bottom-right corner,
//   5. reports the native close event back to the Blazor host.
// For the native controls it adds keyboard, focus, table, menu and window
// behaviour, mostly delegated from the document so it needs no interop.
//
// Functions the components call (window.quasarUi):
//   dialogs.show(element, options, dotNetRef), dialogs.close(element), dialogs.dispose(element)
//   drawers (also used by quasar-sdk.js)
//   focus, focusFirstInvalid, resetInputValue, setIndeterminate, copyText, downloadText,
//   readLocal, writeLocal, syncListbox, listbox.reveal, menuObserve, menuFocusFirst,
//   setPopoverOpen, sizeObserve, sizeStop, windows.attach, windows.detach, windows.measure,
//   isPopoverOpen, popoverOwner (small guarded helpers the blocks below share)
// They are internal to the kit: plugins use the components, not these functions.
//
// The host component calls show once after its first render. A dialog is closed
// either by the host calling close or by the user (Escape, backdrop click). In
// both cases the browser's native close event calls
// dotNetRef.OnNativeClosedAsync(reason), which lets the service complete the
// caller's result and remove the entry from the render tree.
(function () {
    "use strict";

    // Per-element state. A WeakMap lets the element be garbage collected once
    // Blazor removes it; dispose() also deletes the entry eagerly.
    const states = new WeakMap();

    // Number of open modal dialogs that requested a scroll lock. Reference
    // counting keeps the page locked until the last such dialog closes, which
    // matters when dialogs are stacked.
    let scrollLocks = 0;

    // The modal dialogs this script opened, the last one shown on top. Escape pressed while focus has fallen to the page body
    // belongs to the top one.
    const openModals = [];

    // Smallest size a modeless dialog may shrink to while resizing. The values
    // keep the header and footer usable; the actual limit is reduced on a
    // viewport smaller than this.
    const minDialogWidth = 280;
    const minDialogHeight = 180;

    // Dialog descriptions are DOM elements inside the rendered dialog. The
    // host assigns an id once so aria-describedby can point at the message.
    let nextDescriptionId = 0;

    /**
     * Locks page scrolling for a modal dialog. The CSS class also reserves the
     * scrollbar gutter so the layout does not jump when the scrollbar hides.
     */
    function lockScroll() {
        if (scrollLocks++ === 0)
            document.documentElement.classList.add("quasar-dialog-open");
    }

    /**
     * Releases one scroll lock. Safe to call only once per matching lock;
     * cleanup() tracks whether the dialog acquired one.
     */
    function unlockScroll() {
        if (scrollLocks > 0 && --scrollLocks === 0)
            document.documentElement.classList.remove("quasar-dialog-open");
    }

    /**
     * Returns true when viewport coordinates (x, y) are outside the dialog's
     * border box.
     */
    function isOutside(dialog, x, y) {
        const rect = dialog.getBoundingClientRect();
        return x < rect.left || x > rect.right || y < rect.top || y > rect.bottom;
    }

    // A menu, tooltip or suggestion list inside the dialog is drawn in the top layer and can reach past the dialog's
    // box. A press on it is a press on the dialog's own content, never on the backdrop.
    function inOpenPopover(target) {
        try {
            return target instanceof Element && target.closest(':popover-open') !== null;
        } catch {
            return false;
        }
    }

    // A data grid row in its edit form (data-quasar-editing) ends the edit on Escape, in Blazor, which handles the key after
    // this script and cannot cancel it for one key only. That press is the row's, so a dialog or drawer around it stays.
    function inEditingRow(target) {
        return target instanceof Element && target.closest('[data-quasar-editing="true"]') !== null;
    }

    /**
     * Clamps a proposed top-left position so at least an 8px strip of the
     * dialog stays reachable inside the viewport. The viewport is re-read on
     * every move so resizing the window cannot strand the dialog off-screen.
     */
    function clampToViewport(dialog, left, top) {
        const maxLeft = Math.max(8, window.innerWidth - dialog.offsetWidth - 8);
        const maxTop = Math.max(8, window.innerHeight - dialog.offsetHeight - 8);
        return {
            left: Math.min(Math.max(8, left), maxLeft),
            top: Math.min(Math.max(8, top), maxTop),
        };
    }

    /**
     * Gives a modeless dialog its initial centered position. Position is fixed
     * rather than absolute so page scrolling does not move the dialog. The
     * inline inset values are read by setupDrag() on the first move.
     */
    function positionModeless(dialog) {
        dialog.style.position = "fixed";
        dialog.style.margin = "0";
        dialog.style.right = "auto";
        dialog.style.bottom = "auto";
        const position = clampToViewport(
            dialog,
            (window.innerWidth - dialog.offsetWidth) / 2,
            (window.innerHeight - dialog.offsetHeight) / 2);
        dialog.style.left = position.left + "px";
        dialog.style.top = position.top + "px";
    }

    /**
     * Adds pointer dragging and arrow-key movement to a modeless dialog.
     *
     * Dragging uses pointer events with capture, so a fast pointer that leaves
     * the handle keeps moving the dialog until the button is released. Arrow
     * keys move by 10px, or 1px with Shift, and prevent page scrolling while
     * the handle has focus.
     *
     * Returns a cleanup function that removes every listener. The host calls it
     * when the dialog closes or is disposed.
     */
    function setupDrag(dialog, handle) {
        let pointerId = null;
        let startX = 0;
        let startY = 0;
        let startLeft = 0;
        let startTop = 0;

        const moveTo = (left, top) => {
            const position = clampToViewport(dialog, left, top);
            dialog.style.left = position.left + "px";
            dialog.style.top = position.top + "px";
        };

        const pointerdown = event => {
            // Only the primary button drags. preventDefault avoids text
            // selection and the browser's own drag behavior.
            if (event.button !== 0)
                return;
            event.preventDefault();
            pointerId = event.pointerId;
            const rect = dialog.getBoundingClientRect();
            startX = event.clientX;
            startY = event.clientY;
            startLeft = rect.left;
            startTop = rect.top;
            handle.setPointerCapture(event.pointerId);
        };

        const pointermove = event => {
            if (event.pointerId !== pointerId)
                return;
            moveTo(startLeft + event.clientX - startX, startTop + event.clientY - startY);
        };

        const pointerup = event => {
            if (event.pointerId !== pointerId)
                return;
            pointerId = null;
            // Releasing a capture that the browser already dropped throws; it
            // is harmless because the drag is over either way.
            try {
                handle.releasePointerCapture(event.pointerId);
            } catch {
                // The browser may already have released the capture.
            }
        };

        const keydown = event => {
            const step = event.shiftKey ? 1 : 10;
            const rect = dialog.getBoundingClientRect();
            let left = rect.left;
            let top = rect.top;
            switch (event.key) {
                case "ArrowLeft": left -= step; break;
                case "ArrowRight": left += step; break;
                case "ArrowUp": top -= step; break;
                case "ArrowDown": top += step; break;
                default: return;
            }
            event.preventDefault();
            moveTo(left, top);
        };

        handle.addEventListener("pointerdown", pointerdown);
        handle.addEventListener("pointermove", pointermove);
        handle.addEventListener("pointerup", pointerup);
        handle.addEventListener("pointercancel", pointerup);
        handle.addEventListener("keydown", keydown);

        return () => {
            handle.removeEventListener("pointerdown", pointerdown);
            handle.removeEventListener("pointermove", pointermove);
            handle.removeEventListener("pointerup", pointerup);
            handle.removeEventListener("pointercancel", pointerup);
            handle.removeEventListener("keydown", keydown);
        };
    }

    /**
     * Clamps a proposed outer size so the dialog keeps its top-left corner,
     * stays inside the viewport with an 8px gutter, and cannot collapse below
     * the usable minimum. The viewport is re-read on every move so window
     * resizing cannot strand the bottom-right corner off-screen.
     */
    function clampSize(dialog, width, height) {
        const rect = dialog.getBoundingClientRect();
        const availableWidth = Math.max(1, window.innerWidth - rect.left - 8);
        const availableHeight = Math.max(1, window.innerHeight - rect.top - 8);
        const minimumWidth = Math.min(minDialogWidth, availableWidth);
        const minimumHeight = Math.min(minDialogHeight, availableHeight);
        return {
            width: Math.min(Math.max(minimumWidth, width), availableWidth),
            height: Math.min(Math.max(minimumHeight, height), availableHeight),
        };
    }

    /**
     * Adds pointer resizing and arrow-key resizing to the bottom-right corner
     * of a modeless dialog.
     *
     * The top-left corner stays fixed, which matches the standard window
     * resize grip. Width and height are written as inline styles, so the
     * dialog's content region scrolls inside the new size instead of
     * stretching the page.
     *
     * Returns a cleanup function that removes every listener.
     */
    function setupResize(dialog, handle) {
        let pointerId = null;
        let startX = 0;
        let startY = 0;
        let startWidth = 0;
        let startHeight = 0;

        const resizeTo = (width, height) => {
            const size = clampSize(dialog, width, height);
            dialog.style.width = size.width + "px";
            dialog.style.height = size.height + "px";
        };

        const pointerdown = event => {
            // Only the primary button resizes. preventDefault avoids text
            // selection and the browser's own image/file drag behavior.
            if (event.button !== 0)
                return;
            event.preventDefault();
            pointerId = event.pointerId;
            const rect = dialog.getBoundingClientRect();
            startX = event.clientX;
            startY = event.clientY;
            startWidth = rect.width;
            startHeight = rect.height;
            handle.setPointerCapture(event.pointerId);
        };

        const pointermove = event => {
            if (event.pointerId !== pointerId)
                return;
            resizeTo(startWidth + event.clientX - startX, startHeight + event.clientY - startY);
        };

        const pointerup = event => {
            if (event.pointerId !== pointerId)
                return;
            pointerId = null;
            try {
                handle.releasePointerCapture(event.pointerId);
            } catch {
                // The browser may already have released the capture.
            }
        };

        const keydown = event => {
            const step = event.shiftKey ? 1 : 10;
            const rect = dialog.getBoundingClientRect();
            let width = rect.width;
            let height = rect.height;
            switch (event.key) {
                case "ArrowLeft": width -= step; break;
                case "ArrowRight": width += step; break;
                case "ArrowUp": height -= step; break;
                case "ArrowDown": height += step; break;
                default: return;
            }
            event.preventDefault();
            resizeTo(width, height);
        };

        handle.addEventListener("pointerdown", pointerdown);
        handle.addEventListener("pointermove", pointermove);
        handle.addEventListener("pointerup", pointerup);
        handle.addEventListener("pointercancel", pointerup);
        handle.addEventListener("keydown", keydown);

        return () => {
            handle.removeEventListener("pointerdown", pointerdown);
            handle.removeEventListener("pointermove", pointermove);
            handle.removeEventListener("pointerup", pointerup);
            handle.removeEventListener("pointercancel", pointerup);
            handle.removeEventListener("keydown", keydown);
        };
    }

    /**
     * Removes native listeners, drag/resize listeners, and any scroll lock.
     * Safe to call more than once; the drag cleanup is cleared after the first
     * call.
     */
    function cleanup(state) {
        const dialog = state.element;
        dialog.removeEventListener("cancel", state.cancel);
        dialog.removeEventListener("close", state.close);
        window.removeEventListener("keydown", state.keydown);
        dialog.removeEventListener("pointerdown", state.pointerdown);
        dialog.removeEventListener("pointerup", state.pointerup);
        state.dragCleanup?.();
        state.dragCleanup = null;
        state.resizeCleanup?.();
        state.resizeCleanup = null;
        const modalIndex = openModals.indexOf(state);
        if (modalIndex >= 0)
            openModals.splice(modalIndex, 1);
        state.descriptionObserver?.disconnect();
        state.descriptionObserver = null;
        if (state.locked) {
            state.locked = false;
            unlockScroll();
        }
    }

    /**
     * Reports closure to Blazor exactly once. It runs after the native close
     * event, so the DOM is already closed when the component is removed.
     *
     * The circuit can disappear while a dialog is closing (browser refresh,
     * tab close). The interop call then rejects; the rejection is swallowed
     * because there is no Blazor state left to update.
     */
    function notifyClosed(state, reason) {
        if (state.notified)
            return;
        state.notified = true;
        cleanup(state);
        states.delete(state.element);
        try {
            void state.dotNetRef.invokeMethodAsync("OnNativeClosedAsync", reason).catch(() => {
                // The Blazor circuit can disappear while the dialog is closing.
            });
        } catch {
            // The interop call can also fail synchronously before it returns a promise.
        }
    }

    /**
     * Points aria-describedby at the dialog's description element and keeps it
     * valid when Blazor renders or replaces the body after the dialog opens.
     * A caller-supplied aria-describedby wins; the host only changes an
     * attribute it set itself.
     */
    function syncDescription(dialog, state) {
        if (state.notified || !dialog.isConnected)
            return;

        const description = dialog.querySelector("[data-quasar-dialog-description]");
        const hasText = description && description.textContent.trim().length > 0;
        const current = dialog.getAttribute("aria-describedby");

        if (!hasText) {
            if (state.descriptionId && current === state.descriptionId)
                dialog.removeAttribute("aria-describedby");
            state.descriptionId = null;
            return;
        }

        if (!description.id || document.getElementById(description.id) !== description) {
            let id;
            do {
                id = "quasar-dialog-description-" + (++nextDescriptionId);
            } while (document.getElementById(id));
            description.id = id;
        }

        if (!current || (state.descriptionId && current === state.descriptionId)) {
            dialog.setAttribute("aria-describedby", description.id);
            state.descriptionId = description.id;
        }
    }

    /**
     * Wires one native dialog element and opens it.
     *
     * options:
     *   modal            true (default) uses showModal(); false uses show().
     *   draggable        modeless only; adds the drag handle behavior.
     *   resizable        modeless only; adds the bottom-right resize grip.
     *   closeOnEscapeKey false prevents Escape from closing the dialog.
     *   backdropClick    modal only; false prevents backdrop dismissal.
     *   lockScroll       modal only; false leaves the page scrollable.
     *   focusDialog      true focuses the dialog container instead of the
     *                    first focusable descendant.
     */
    function attach(dialog, dotNetRef, options) {
        const modal = options.modal !== false;
        const state = {
            element: dialog,
            dotNetRef,
            options,
            locked: false,
            notified: false,
            closing: false,
            dismissed: false,
            pointerDownOutside: false,
            dragCleanup: null,
            resizeCleanup: null,
            descriptionId: null,
            descriptionObserver: null,
        };

        // Native modal dialogs fire "cancel" for Escape before closing. A
        // non-modal dialog does not, so modeless Escape handling is a keydown
        // listener below.
        state.cancel = event => {
            if (options.closeOnEscapeKey === false)
                event.preventDefault();
        };

        // "close" only for the host's own close request; Escape and a backdrop click are the user dismissing the dialog,
        // for a modeless dialog too, where this script closes it itself.
        state.close = () => {
            notifyClosed(state, state.closing && !state.dismissed ? "close" : "dismissed");
        };

        // Escape inside the dialog. It is decided on the window, after every listener on the document has seen the key
        // (the kit's own and Blazor's @onkeydown): a control inside the dialog that uses Escape (a suggestion list, a
        // click-opened tooltip, a cell editor, a row edit) cancels it with preventDefault, and then the dialog stays.
        // Modal dialogs close through the native "cancel" event, which that preventDefault also stops. A locked dialog
        // cancels the key here, so the browser never closes it, while the controls inside it still get the key.
        //
        // The contract for a control inside the dialog that has a popup of its own and keeps focus outside it (a suggestion
        // list whose input holds focus): it cancels Escape with preventDefault itself, as the combobox handler below does.
        // This script cannot know about such a control.
        state.keydown = event => {
            if (event.key !== "Escape" || state.notified)
                return;
            // Focus fell to the page body inside an open modal (the focused control was removed or disabled): everything
            // outside the modal is inert, so the key is the top modal dialog's. A locked one cancels it here, because the
            // browser's own cancel event is no longer cancelable after repeated close requests without a new user activation.
            if (modal && options.closeOnEscapeKey === false
                && (event.target === document.body || event.target === document.documentElement)
                && openModals[openModals.length - 1] === state) {
                event.preventDefault();
                return;
            }

            if (!(event.target instanceof Element) || !dialog.contains(event.target))
                return;
            // Escape that closes an open menu or popover inside the dialog belongs to that popup: the browser closes it
            // after this listener, so the key is neither cancelled (the popup would stay open) nor used to close the dialog.
            if (inOpenPopover(event.target))
                return;
            // A locked dialog, or a grid row that ends its edit on this press: the key is cancelled, so the browser does
            // not close a modal dialog either.
            if (options.closeOnEscapeKey === false || inEditingRow(event.target)) {
                event.preventDefault();
                return;
            }
            if (modal || event.defaultPrevented)
                return;
            state.closing = true;
            state.dismissed = true;
            dialog.close();
        };

        // A click only counts as a backdrop click when both the press and the
        // release happen outside the dialog. This prevents dragging a text
        // selection out of the dialog from dismissing it.
        state.pointerdown = event => {
            state.pointerDownOutside = !inOpenPopover(event.target) && isOutside(dialog, event.clientX, event.clientY);
        };

        state.pointerup = event => {
            if (!state.pointerDownOutside || options.backdropClick === false)
                return;
            if (!inOpenPopover(event.target) && isOutside(dialog, event.clientX, event.clientY)) {
                state.closing = true;
                state.dismissed = true;
                dialog.close();
            }
        };

        dialog.addEventListener("cancel", state.cancel);
        dialog.addEventListener("close", state.close);
        window.addEventListener("keydown", state.keydown);
        if (modal) {
            dialog.addEventListener("pointerdown", state.pointerdown);
            dialog.addEventListener("pointerup", state.pointerup);
        }

        states.set(dialog, state);

        syncDescription(dialog, state);
        state.descriptionObserver = new MutationObserver(
            () => syncDescription(dialog, state));
        state.descriptionObserver.observe(dialog, {
            childList: true,
            characterData: true,
            subtree: true,
        });

        if (modal) {
            if (options.lockScroll !== false) {
                state.locked = true;
                lockScroll();
            }
            openModals.push(state);
            dialog.showModal();
        } else {
            dialog.show();
            positionModeless(dialog);
            if (options.draggable !== false) {
                const handle = dialog.querySelector(".quasar-dialog-drag-handle");
                if (handle)
                    state.dragCleanup = setupDrag(dialog, handle);
            }
            if (options.resizable !== false) {
                const handle = dialog.querySelector(".quasar-dialog-resize-handle");
                if (handle)
                    state.resizeCleanup = setupResize(dialog, handle);
            }
        }

        // Explicit dialog focus is useful when the body has no focusable
        // control. tabIndex=-1 makes the element programmatically focusable
        // without adding it to the tab order.
        if (options.focusDialog === true) {
            dialog.tabIndex = -1;
            dialog.focus();
        }
    }

    window.quasarUi = window.quasarUi || {};

    // The one place the script asks whether a popover is open. ":popover-open" is a syntax error for matches() in a browser
    // without popovers (Safari before 17, Firefox before 125, Chrome before 114); there nothing is open, so the answer is
    // false and no handler throws.
    window.quasarUi.isPopoverOpen = (element) => {
        try {
            return element instanceof Element && element.matches(':popover-open');
        } catch {
            return false;
        }
    };

    // The control that owns a menu or popover (its aria-controls names the panel). A panel without an id has no owner: an
    // empty id would build [aria-controls=""], which matches any element with an empty aria-controls.
    window.quasarUi.popoverOwner = (panel) => panel && panel.id
        ? document.querySelector(`[aria-controls="${CSS.escape(panel.id)}"]`)
        : null;

    // Moves focus to the element with the given id. Used by the fields after the
    // clear button removes itself.
    window.quasarUi.focus = (id) => {
        let element = document.getElementById(id);
        if (!element)
            return;

        // A group (radio buttons, chips, toggles, stars) is not focusable itself: focus goes to its chosen control, or its first.
        if (!element.matches('input, button, select, textarea, a[href], [tabindex]')) {
            const inner = element.querySelector('input:checked:not(:disabled)')
                || element.querySelector('input:not(:disabled), button:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])');
            if (inner instanceof HTMLElement)
                element = inner;
        }

        element.focus();
        // A re-created text field starts with the caret at the front.
        if (element instanceof HTMLInputElement && element.type === 'text') {
            const end = element.value.length;
            element.setSelectionRange(end, end);
        }
    };

    // Puts the drawn text back into a field that was just locked, when the browser still holds text the user typed and
    // did not commit. The element stays, so focus and selection are kept; a field holding nothing typed is not touched.
    window.quasarUi.resetInputValue = (id, value) => {
        const element = document.getElementById(id);
        if (!(element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement))
            return;

        const text = typeof value === 'string' ? value : '';
        if (element.value !== text)
            element.value = text;
    };

    // Shows or hides a manual popover listbox and keeps the active option in view.
    // Used by QuasarAutocomplete, whose focus stays in the input.
    window.quasarUi.syncListbox = (id, open) => {
        const list = document.getElementById(id);
        if (!list)
            return;

        try {
            const shown = list.matches(':popover-open');
            if (open && !shown)
                list.showPopover();
            else if (!open && shown)
                list.hidePopover();
        } catch { /* a detached or unsupported popover is simply not shown */ }

        if (open) {
            const active = list.querySelector('[aria-selected="true"]');
            if (active && typeof active.scrollIntoView === 'function')
                active.scrollIntoView({ block: 'nearest' });
        }
    };

    // Where the copy fallback puts its textarea. While a modal dialog is open everything outside
    // it is inert and cannot take focus, so the textarea goes inside the dialog that holds focus,
    // or else the last open modal dialog, and only then the page body.
    const copyHost = () => {
        const active = document.activeElement;
        const dialog = active && typeof active.closest === 'function' ? active.closest('dialog[open]') : null;
        if (dialog)
            return dialog;

        try {
            const modals = document.querySelectorAll('dialog:modal');
            if (modals.length > 0)
                return modals[modals.length - 1];
        } catch { /* a browser without :modal has no inert body either */ }

        return document.body;
    };

    // Copies text to the clipboard. Returns true only when the text was copied, false when the
    // browser refuses. Used by QuasarCopyablePath and the data grid. The textarea fallback covers
    // non-secure contexts such as plain HTTP on a LAN address; it gives focus back to the element
    // that had it, so a keyboard user stays on the copy button.
    window.quasarUi.copyText = async (text) => {
        try {
            if (navigator.clipboard && window.isSecureContext) {
                await navigator.clipboard.writeText(text);
                return true;
            }
        } catch { /* fall through to the fallback */ }

        const previous = document.activeElement;
        let area = null;
        try {
            area = document.createElement('textarea');
            area.value = String(text ?? '');
            area.setAttribute('readonly', '');
            area.setAttribute('aria-hidden', 'true');
            area.tabIndex = -1;
            area.style.position = 'fixed';
            area.style.top = '0';
            area.style.left = '0';
            area.style.opacity = '0';
            area.style.pointerEvents = 'none';
            copyHost().appendChild(area);
            area.focus({ preventScroll: true });
            area.select();
            // execCommand copies whatever is selected. When the textarea could not take focus the
            // selection is something else, so that copy is not reported as a success.
            if (document.activeElement !== area)
                return false;

            return document.execCommand('copy') === true;
        } catch {
            return false;
        } finally {
            if (area && area.parentNode)
                area.parentNode.removeChild(area);
            if (previous && previous !== area && previous.isConnected && typeof previous.focus === 'function'
                && previous !== document.body && document.activeElement !== previous) {
                try { previous.focus({ preventScroll: true }); } catch { /* focus is a courtesy */ }
            }
        }
    };

    // Keyboard and focus behaviour for the native controls in Quasar.Ui.Abstractions.
    // Everything is delegated from the document, so the components need no interop
    // and keep working when they render later or inside a native dialog. Without
    // this script the controls still work; they only lose these refinements.
    (function installControlBehaviour() {
        const tabKeys = new Set(['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End']);
        const menuKeys = new Set(['ArrowDown', 'ArrowUp', 'Home', 'End']);
        // A whole-number field cannot hold these. A native number input accepts them
        // as typed text and only drops the value later.
        const integerBlockedKeys = new Set(['.', ',', 'e', 'E', '+']);
        const popoverOpen = window.quasarUi.isPopoverOpen;
        // Alt, Ctrl and Meta with an arrow, Home or End are the browser's (history, page top and bottom) or the screen
        // reader's: the controls below leave them alone, and so does the script.
        const plainKey = (event) => !event.altKey && !event.ctrlKey && !event.metaKey;

        // Items of this menu only: a submenu keeps its own items.
        const menuItems = (menu) =>
            Array.from(menu.querySelectorAll('[role="menuitem"]:not(:disabled)'))
                .filter((item) => item.closest('[data-quasar-menu]') === menu);

        document.addEventListener('keydown', (event) => {
            const target = event.target;
            if (!(target instanceof Element))
                return;

            // Whole-number fields: ignore the keys that can only make a decimal,
            // an exponent or (for unsigned fields) a negative number. Shortcuts such
            // as Ctrl+V are left alone.
            if (target instanceof HTMLInputElement && target.hasAttribute('data-quasar-integer')
                && !event.ctrlKey && !event.metaKey && !event.altKey) {
                if (integerBlockedKeys.has(event.key)
                    || (event.key === '-' && target.hasAttribute('data-quasar-unsigned'))) {
                    event.preventDefault();
                    return;
                }
            }

            // An open combobox keeps focus in its input while Blazor moves the
            // active option. Stop the keys that would also move the caret, close
            // the surrounding dialog, or submit a form.
            // data-quasar-expanded says there are options to move through (arrow keys, Enter);
            // data-quasar-open says the popup is showing, which can be only a status row such as
            // "No results": Escape closes that popup first and not the dialog around it.
            if (target.hasAttribute('data-quasar-combobox')) {
                const hasOptions = target.getAttribute('data-quasar-expanded') === 'true';
                const isOpen = hasOptions || target.getAttribute('data-quasar-open') === 'true';
                if ((hasOptions && (event.key === 'ArrowDown' || event.key === 'ArrowUp'
                        || (event.key === 'Enter' && target.hasAttribute('data-quasar-active'))))
                    || (isOpen && event.key === 'Escape')) {
                    event.preventDefault();

                    // Close the list here as well. If the connection to the server was lost the
                    // component never answers, and without this the list would stay "open" and
                    // swallow Escape from then on, so a surrounding dialog could not be closed.
                    if (event.key === 'Escape') {
                        target.setAttribute('data-quasar-expanded', 'false');
                        target.setAttribute('data-quasar-open', 'false');
                        const list = document.getElementById(target.getAttribute('aria-controls') || '');
                        if (list && popoverOpen(list))
                            list.hidePopover();
                    }

                    return;
                }
            }

            // Tabs: Blazor moves the selection and focus. This only stops the
            // browser from also scrolling the page for the same keys.
            const tablist = target.closest('.quasar-tablist');
            const upDown = event.key === 'ArrowUp' || event.key === 'ArrowDown';
            if (tabKeys.has(event.key) && tablist && plainKey(event) && (!upDown || tablist.getAttribute('aria-orientation') === 'vertical')) {
                event.preventDefault();
                return;
            }

            const menu = target.closest('[data-quasar-menu]');
            // A text field, a text area, a select or editable text inside the menu keeps its own keys (caret, line start and end,
            // the options of a select); only the menu's items take the menu's keys.
            const inField = target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement
                || target instanceof HTMLSelectElement || target.isContentEditable;
            if (menu && menuKeys.has(event.key) && plainKey(event) && !inField) {
                const items = menuItems(menu);
                if (items.length === 0)
                    return;

                event.preventDefault();
                const current = items.indexOf(document.activeElement);
                let next;
                if (event.key === 'Home')
                    next = 0;
                else if (event.key === 'End')
                    next = items.length - 1;
                else if (event.key === 'ArrowDown')
                    next = (current + 1) % items.length;
                else
                    // From a focus that is not an item (current is -1), ArrowUp goes to the last item.
                    next = current < 0 ? items.length - 1 : (current - 1 + items.length) % items.length;
                items[next].focus();
                return;
            }

            // Escape dismisses a shown tooltip until the pointer or focus leaves, and that press is the tooltip's: a dialog or
            // drawer around it stays (a second Escape closes it), as it does for a tooltip a click opened. A tooltip that is
            // not on screen (no text, switched off, still inside its show delay, already dismissed) takes nothing, and a
            // click tooltip is closed by its own handler.
            if (event.key === 'Escape') {
                let dismissed = false;
                document
                    .querySelectorAll('.quasar-tip:not([data-quasar-tip-click]):hover, .quasar-tip:not([data-quasar-tip-click]):focus-within')
                    .forEach((tooltip) => {
                        const text = tooltip.querySelector(':scope > .quasar-tip-text');
                        if (text && !tooltip.classList.contains('is-dismissed') && !tooltip.classList.contains('is-off')
                            && !tooltip.classList.contains('is-open') && Number.parseFloat(getComputedStyle(text).opacity) > 0)
                            dismissed = true;
                        tooltip.classList.add('is-dismissed');
                    });
                if (dismissed)
                    event.preventDefault();
            }
        });

        // Capturing, because pointerleave does not bubble.
        document.addEventListener('pointerleave', (event) => {
            if (event.target instanceof Element && event.target.classList.contains('quasar-tip'))
                event.target.classList.remove('is-dismissed');
        }, true);

        document.addEventListener('focusout', (event) => {
            const target = event.target;
            if (!(target instanceof Element))
                return;

            const tooltip = target.closest('.quasar-tip.is-dismissed');
            if (tooltip && !(event.relatedTarget instanceof Node && tooltip.contains(event.relatedTarget)))
                tooltip.classList.remove('is-dismissed');

            // A menu closes when focus moves to something outside it. A null
            // target means a click on a non-focusable part of the menu itself.
            // A submenu sits inside its parent menu, so when focus leaves both, every menu in the chain that does not
            // hold the next focus target closes, from the innermost out; it stops at the first one that holds it.
            const next = event.relatedTarget;
            if (!(next instanceof Node))
                return;

            for (let menu = target.closest('[data-quasar-menu], [data-quasar-popover]'); menu;
                menu = menu.parentElement ? menu.parentElement.closest('[data-quasar-menu], [data-quasar-popover]') : null) {
                if (menu.contains(next))
                    break;

                if (!popoverOpen(menu))
                    continue;

                // A click on the button that owns the panel must toggle it. Hiding it
                // here would let the same click open it again.
                const invoker = next instanceof Element ? next.closest('[popovertarget]') : null;
                if (invoker && invoker.getAttribute('popovertarget') === menu.id)
                    return;

                menu.hidePopover();
            }
        });

        // The toggle event does not bubble, so listen while it is captured.
        document.addEventListener('toggle', (event) => {
            const menu = event.target;
            if (!(menu instanceof HTMLElement))
                return;

            // A QuasarDisclosure the browser opened or closed itself (find in page opens the one holding the match) tells
            // its component, which draws data-quasar-open. A toggle that only follows the component's own render matches
            // that attribute and is not reported back.
            if (menu instanceof HTMLDetailsElement && menu.classList.contains('quasar-disclosure')) {
                if (menu.open !== (menu.getAttribute('data-quasar-open') === 'true'))
                    menu.dispatchEvent(new CustomEvent(menu.open ? 'quasardisclosureopen' : 'quasardisclosureclose', { bubbles: true }));
                return;
            }

            const isMenu = menu.hasAttribute('data-quasar-menu');
            if (!isMenu && !menu.hasAttribute('data-quasar-popover'))
                return;

            const open = event.newState === 'open';
            if (!open)
                delete menu.dataset.quasarHoverOpen;
            const trigger = window.quasarUi.popoverOwner(menu);
            if (trigger)
                trigger.setAttribute('aria-expanded', open ? 'true' : 'false');

            if (open) {
                // A menu focuses its first item; a popover its first control.
                const first = isMenu
                    ? menuItems(menu)[0]
                    : menu.querySelector('input:not(:disabled), button:not(:disabled), select:not(:disabled), textarea:not(:disabled), [href], [tabindex]:not([tabindex="-1"])');
                if (first && !menu.dataset.quasarHoverOpen)
                    first.focus();
            } else if (!isMenu && trigger && menu.contains(document.activeElement)) {
                // Light dismiss and Escape return focus to the trigger.
                trigger.focus();
            }
        }, true);
    })();

    // Sets the mixed state of a checkbox. A native checkbox only shows it through
    // this script property. Used by the select-all box of QuasarTable.
    window.quasarUi.setIndeterminate = (id, indeterminate) => {
        const box = document.getElementById(id);
        if (box instanceof HTMLInputElement)
            box.indeterminate = !!indeterminate;
    };

    // Behaviour for the extra native controls: key capture, slider output, code
    // paste, input masks, drag start for reorderable lists, and drawers. Like the
    // block above it is delegated from the document, so it needs no interop.
    (function installControlExtras() {
        const horizontalKeys = new Set(['ArrowLeft', 'ArrowRight', 'Home', 'End']);
        const verticalKeys = new Set(['ArrowUp', 'ArrowDown', 'Home', 'End']);
        const typing = 'input:not([type="radio"]):not([type="checkbox"]):not([type="button"]), textarea, select, [contenteditable="true"]';

        // Composite controls move focus themselves. Stop the browser from also
        // scrolling the page for the keys they use, except while typing in a field.
        document.addEventListener('keydown', (event) => {
            const target = event.target;
            if (!(target instanceof Element) || event.ctrlKey || event.metaKey || event.altKey)
                return;

            const host = target.closest('[data-quasar-capture-keys]');
            if (!host || target.matches(typing) || target.closest('.quasar-carousel-slide, .quasar-tree-label'))
                return;

            const mode = host.getAttribute('data-quasar-capture-keys');
            // A tree also uses Space, which would otherwise scroll the page.
            const captured = mode === 'horizontal' ? horizontalKeys
                : mode === 'vertical' ? verticalKeys
                    : mode === 'tree' ? new Set([...horizontalKeys, ...verticalKeys, ' '])
                        : mode === 'grid' ? new Set([...horizontalKeys, ...verticalKeys, 'PageUp', 'PageDown'])
                            : new Set([...horizontalKeys, ...verticalKeys]);
            if (captured.has(event.key))
                event.preventDefault();
        });

        document.addEventListener('input', (event) => {
            const target = event.target;
            if (!(target instanceof HTMLInputElement))
                return;

            // A slider with a unit says its value with the unit (aria-valuetext); the page draws it from the committed value, so
            // the script keeps it in step with the thumb while it moves, for the slider and for each thumb of a range slider.
            if (target.type === 'range' && target.dataset.unit)
                target.setAttribute('aria-valuetext', target.value + target.dataset.unit);

            // Slider: the browser updates the output while the thumb moves.
            if (target.hasAttribute('data-quasar-slider')) {
                const output = target.closest('.quasar-slider-row')?.querySelector('output');
                if (output)
                    output.textContent = target.value + (target.dataset.unit || '');
                return;
            }

            // Masked field: format as the user types and keep the caret on the
            // same character. The same rule runs on the server when the value commits.
            if (target.hasAttribute('data-quasar-mask')) {
                const mask = target.getAttribute('data-quasar-mask') || '';
                const caret = target.selectionStart ?? target.value.length;
                const typedBefore = slotCharsIn(mask, applyMask(mask, target.value.slice(0, caret)));
                const formatted = applyMask(mask, target.value);
                if (formatted !== target.value)
                    target.value = formatted;

                let position = 0;
                let seen = 0;
                while (position < formatted.length && seen < typedBefore) {
                    if (isMaskSlot(mask[position]))
                        seen++;
                    position++;
                }
                target.setSelectionRange(position, position);
            }
        });

        const isMaskSlot = (token) => token === '0' || token === 'a' || token === '*';
        const maskFits = (token, character) =>
            token === '0' ? /[0-9]/.test(character)
                : token === 'a' ? /[A-Za-z]/.test(character)
                    : /[A-Za-z0-9]/.test(character);

        // Mirrors QuasarMask.Apply.
        function applyMask(mask, text) {
            if (!mask)
                return text;
            if (!text)
                return '';

            let output = '';
            let pending = '';
            let index = 0;
            for (let position = 0; position < mask.length; position++) {
                const token = mask[position];
                if (!isMaskSlot(token)) {
                    pending += token;
                    if (index < text.length && text[index] === token)
                        index++;
                    continue;
                }

                while (index < text.length && !maskFits(token, text[index]))
                    index++;
                if (index >= text.length)
                    break;

                output += pending + text[index];
                pending = '';
                index++;
            }

            return output;
        }

        function slotCharsIn(mask, formatted) {
            let count = 0;
            for (let position = 0; position < formatted.length; position++) {
                if (isMaskSlot(mask[position]))
                    count++;
            }

            return count;
        }

        // Firefox does not start a drag without data on the transfer object.
        document.addEventListener('dragstart', (event) => {
            const target = event.target instanceof Element ? event.target : null;
            // Only the grip starts a reorder drag. A link or image dragged inside a row keeps the browser's own drag.
            const fromGrip = !!target && !!target.closest('.quasar-table-grip, .quasar-reorder-handle');
            const item = fromGrip ? target.closest('[data-quasar-reorder-item]') : null;
            if (item && event.dataTransfer) {
                event.dataTransfer.effectAllowed = 'move';
                try { event.dataTransfer.setData('text/plain', ''); } catch { /* the drag still works in other browsers */ }
                // The grip starts the drag, so the browser would draw only the grip. The whole row is the drag image, held
                // at the point the user grabbed it.
                try {
                    const box = item.getBoundingClientRect();
                    event.dataTransfer.setDragImage(item, Math.max(0, event.clientX - box.left), Math.max(0, event.clientY - box.top));
                } catch { /* the browser keeps its own drag image */ }
            }
        });

        // Drawers. A wide screen keeps the drawer in the layout (data-open); a
        // narrow one slides it over the page (data-overlay-open) and makes the
        // rest of the page inert until it closes.
        const narrow = window.matchMedia('(max-width: 900px)');
        let opener = null;

        const drawerById = (id) => id ? document.getElementById(id) : null;
        const isOpen = (drawer) => narrow.matches
            ? drawer.hasAttribute('data-overlay-open')
            : drawer.hasAttribute('data-open');

        function syncToggles() {
            for (const toggle of document.querySelectorAll('[data-quasar-drawer-toggle]')) {
                const drawer = drawerById(toggle.getAttribute('data-quasar-drawer-toggle'));
                toggle.setAttribute('aria-expanded', String(!!drawer && isOpen(drawer)));
            }
        }

        // Everything that is not the drawer is made inert: at each level from the
        // drawer up to the body, the siblings of the branch that holds the drawer. A
        // drawer inside a plugin page therefore also shuts out the dashboard around it.
        const inertSkip = new Set(['SCRIPT', 'STYLE', 'LINK', 'TEMPLATE', 'NOSCRIPT']);
        function setInert(drawer, inert) {
            for (let branch = drawer; branch && branch !== document.body && branch.parentElement; branch = branch.parentElement) {
                for (const element of Array.from(branch.parentElement.children)) {
                    if (element === branch || inertSkip.has(element.tagName)
                        || element.hasAttribute('data-quasar-drawer-scrim'))
                        continue;

                    if (inert) {
                        if (!element.inert) {
                            element.inert = true;
                            element.setAttribute('data-quasar-inert', '');
                        }
                    } else if (element.hasAttribute('data-quasar-inert')) {
                        element.inert = false;
                        element.removeAttribute('data-quasar-inert');
                    }
                }
            }
        }

        function setDrawer(drawer, open, trigger) {
            if (narrow.matches) {
                const wasOpen = drawer.hasAttribute('data-overlay-open');
                // One overlay at a time: the page marks its inert elements with one shared attribute, so a second open
                // overlay would release the first one's marks when it closes. Another open overlay closes first.
                const others = open
                    ? Array.from(document.querySelectorAll('[data-quasar-drawer][data-overlay-open]')).filter((other) => other !== drawer)
                    : [];
                for (const other of others) {
                    other.removeAttribute('data-overlay-open');
                    setInert(other, false);
                }

                drawer.toggleAttribute('data-overlay-open', open);
                // Closing a drawer that was not open releases nothing: the inert marks belong to the drawer that is open.
                if (open || wasOpen)
                    setInert(drawer, open);
                if (open) {
                    // Remember where focus came from only when no overlay was open: focus goes back there in the end.
                    if (!wasOpen && others.length === 0)
                        opener = trigger || document.activeElement;
                    const first = drawer.querySelector('a[href], button:not(:disabled), input:not(:disabled), select:not(:disabled)');
                    (first || drawer).focus();
                } else if (wasOpen && opener instanceof HTMLElement) {
                    opener.focus();
                    opener = null;
                }
            } else {
                drawer.toggleAttribute('data-open', open);
            }

            syncToggles();
        }

        // Page elements stay inert only while an overlay drawer is open. If the drawer element was
        // removed while open, nothing would ever release them, so release what no drawer holds.
        function releaseStaleInert() {
            if (document.querySelector('[data-quasar-drawer][data-overlay-open]'))
                return;

            for (const element of document.querySelectorAll('[data-quasar-inert]')) {
                element.inert = false;
                element.removeAttribute('data-quasar-inert');
            }
        }

        function closeOverlays() {
            opener = null;
            for (const drawer of document.querySelectorAll('[data-quasar-drawer][data-overlay-open]')) {
                drawer.removeAttribute('data-overlay-open');
                setInert(drawer, false);
            }

            syncToggles();
        }

        document.addEventListener('click', (event) => {
            const target = event.target;
            if (!(target instanceof Element))
                return;

            const toggle = target.closest('[data-quasar-drawer-toggle]');
            if (toggle) {
                const drawer = drawerById(toggle.getAttribute('data-quasar-drawer-toggle'));
                if (drawer)
                    setDrawer(drawer, !isOpen(drawer), toggle);
                return;
            }

            const scrim = target.closest('[data-quasar-drawer-scrim]');
            if (scrim) {
                const drawer = drawerById(scrim.getAttribute('data-quasar-drawer-scrim'));
                if (drawer)
                    setDrawer(drawer, false);
                return;
            }

            // Following a link inside an open overlay drawer closes it.
            const link = target.closest('[data-quasar-drawer] a[href]');
            // A link that opens elsewhere or with a modifier key does not leave the page.
            const staysHere = link && link.target !== '_blank' && event.button === 0
                && !event.ctrlKey && !event.metaKey && !event.shiftKey;
            if (staysHere && narrow.matches) {
                const drawer = link.closest('[data-quasar-drawer]');
                if (drawer && drawer.hasAttribute('data-overlay-open'))
                    setDrawer(drawer, false);
            }
        });

        // Decided on the window, after every listener on the document (the kit's own and Blazor's @onkeydown): Escape
        // that a control inside the drawer already used (a suggestion list, a click-opened tooltip, a cell editor) was
        // cancelled there and does not also close the drawer; nor does Escape that ends a grid row's edit. An open popover
        // closes on the key itself.
        window.addEventListener('keydown', (event) => {
            if (event.key !== 'Escape' || !narrow.matches)
                return;

            const drawer = document.querySelector('[data-quasar-drawer][data-overlay-open]');
            const popoverOpen = () => { try { return drawer.querySelector(':popover-open') !== null; } catch { return false; } };
            if (drawer && !event.defaultPrevented && !popoverOpen() && !inEditingRow(event.target)) {
                event.preventDefault();
                setDrawer(drawer, false);
            }
        });

        narrow.addEventListener('change', closeOverlays);
        if (document.readyState === 'loading')
            document.addEventListener('DOMContentLoaded', syncToggles);
        else
            syncToggles();

        // A toggle or drawer that Blazor renders after the page loaded gets its
        // state when it appears. Only added nodes that are, or contain, one are
        // looked at, which keeps the cost of ordinary page updates small. A drawer
        // whose data-open Blazor changes (DefaultOpen changed on a wide screen)
        // updates its toggles too.
        const drawerParts = '[data-quasar-drawer-toggle], [data-quasar-drawer]';
        let syncScheduled = false;
        new MutationObserver((mutations) => {
            if (syncScheduled)
                return;

            const holdsPart = (node) =>
                node instanceof Element && (node.matches(drawerParts) || node.querySelector(drawerParts) !== null);
            const relevant = mutations.some((mutation) => mutation.type === 'attributes'
                ? mutation.target instanceof Element && mutation.target.hasAttribute('data-quasar-drawer')
                : Array.from(mutation.addedNodes).some(holdsPart) || Array.from(mutation.removedNodes).some(holdsPart));
            if (!relevant)
                return;

            syncScheduled = true;
            requestAnimationFrame(() => {
                syncScheduled = false;
                releaseStaleInert();
                syncToggles();
            });
        }).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-open'] });

        window.quasarUi.drawers = {
            open(id) { const drawer = drawerById(id); if (drawer) setDrawer(drawer, true); },
            close(id) { const drawer = drawerById(id); if (drawer) setDrawer(drawer, false); },
            toggle(id) { const drawer = drawerById(id); if (drawer) setDrawer(drawer, !isOpen(drawer)); },
            closeOverlays,
            sync: syncToggles,
        };
    })();

    window.quasarUi.dialogs = {
        /**
         * Opens an already-rendered <dialog>. A dialog this script already
         * wired is a no-op, which keeps repeated Blazor renders harmless.
         *
         * An element that is gone, not in the page, or open without this script
         * having wired it cannot be opened and nothing would ever report its
         * close, so that throws: the host treats it as a close and finishes the
         * dialog entry instead of leaving the caller's result waiting.
         *
         * If opening fails, listeners and scroll locks are rolled back before
         * the error is rethrown, so the host can finish the dialog entry.
         */
        show(element, options, dotNetRef) {
            if (element && states.has(element))
                return;
            if (!element || !element.isConnected || element.open)
                throw new Error("The dialog element is not in the page or is already open, so it cannot be shown.");

            // A navigation overlay makes the page inert, which would leave this dialog
            // unreachable, so it closes first.
            if (window.quasarUi.drawers)
                window.quasarUi.drawers.closeOverlays();

            const settings = options || {};
            try {
                attach(element, dotNetRef, settings);
            } catch (error) {
                const state = states.get(element);
                if (state) {
                    cleanup(state);
                    states.delete(element);
                }
                throw error;
            }
        },

        /**
         * Requests a native close. The close event then notifies Blazor. When
         * the element is already closed, Blazor is notified directly so the
         * caller's result cannot hang.
         */
        close(element) {
            const state = states.get(element);
            if (!state || state.closing)
                return;
            state.closing = true;
            if (element.open)
                element.close();
            else
                notifyClosed(state, "close");
        },

        /**
         * Releases listeners without notifying Blazor. The host uses this while
         * its component is being disposed, then finishes the entry itself.
         */
        dispose(element) {
            const state = states.get(element);
            if (!state)
                return;
            state.notified = true;
            cleanup(state);
            states.delete(element);
            if (element.open)
                element.close();
        }
    };
})();

// Behaviour for submenus, context menus and touch tooltips. Delegated from the
// document like the rest, so it needs no interop and works for controls that
// render later or inside a native dialog.
(function installPopupExtras() {
    const popoverOpen = window.quasarUi.isPopoverOpen;
    // A browser without popovers (see isPopoverOpen) has no submenu or context menu to open.
    const hasPopovers = typeof HTMLElement.prototype.showPopover === 'function';

    // Submenus: the right arrow, a click or a mouse hover opens one; the left
    // arrow closes it and returns to the item that owns it.
    document.addEventListener('keydown', (event) => {
        const target = event.target;
        if (!(target instanceof Element) || event.ctrlKey || event.metaKey || event.altKey)
            return;

        // In a right-to-left page the submenu opens towards the left, so the two arrows swap.
        const rtl = getComputedStyle(target).direction === 'rtl';
        const openKey = rtl ? 'ArrowLeft' : 'ArrowRight';
        const closeKey = rtl ? 'ArrowRight' : 'ArrowLeft';

        if (event.key === openKey && target.matches('[data-quasar-submenu]')) {
            event.preventDefault();
            const panel = document.getElementById(target.getAttribute('aria-controls') || '');
            if (target.getAttribute('aria-expanded') !== 'true' || !panel || !popoverOpen(panel)) {
                target.click();
                return;
            }

            // Already open (a mouse hover opened it, or focus came back to its item): the key moves into it, as a click
            // on the item does, and a hover-opened submenu stays open once the keyboard is in it.
            delete panel.dataset.quasarHoverOpen;
            const first = panel.querySelector('[role="menuitem"]:not(:disabled)');
            if (first)
                first.focus();
            return;
        }

        // In a text field the arrow keys move the caret (a submenu holds arbitrary content, a field among it).
        if (event.key === closeKey && !target.closest('input, textarea, select, [contenteditable="true"]')) {
            const menu = target.closest('[data-quasar-menu]');
            const parent = menu && menu.parentElement ? menu.parentElement.closest('[data-quasar-menu]') : null;
            if (menu && parent) {
                event.preventDefault();
                menu.hidePopover();
                const owner = window.quasarUi.popoverOwner(menu);
                if (owner instanceof HTMLElement)
                    owner.focus();
            }
        }
    });

    document.addEventListener('pointerover', (event) => {
        if (event.pointerType !== 'mouse' || !(event.target instanceof Element))
            return;

        const row = event.target.closest('[role="menuitem"]');
        if (!row)
            return;

        // Resting on another item of the same menu closes the submenus that hovering opened.
        const menu = row.closest('[data-quasar-menu]');
        if (menu) {
            menu.querySelectorAll('[data-quasar-submenu]').forEach((other) => {
                const panel = other !== row ? document.getElementById(other.getAttribute('aria-controls') || '') : null;
                if (panel && panel.dataset.quasarHoverOpen && popoverOpen(panel))
                    panel.hidePopover();
            });
        }

        // A disabled submenu item does not open its submenu by hovering either.
        if (!hasPopovers || !row.matches('[data-quasar-submenu]') || row.matches(':disabled, [aria-disabled="true"]'))
            return;

        const panel = document.getElementById(row.getAttribute('aria-controls') || '');
        if (!panel || popoverOpen(panel))
            return;

        panel.dataset.quasarHoverOpen = '1';
        panel.showPopover();
    });

    // A click on a submenu item that hovering has already opened keeps it open and moves into it.
    document.addEventListener('click', (event) => {
        const item = event.target instanceof Element ? event.target.closest('[data-quasar-submenu]') : null;
        const panel = item ? document.getElementById(item.getAttribute('aria-controls') || '') : null;
        if (!panel || !panel.dataset.quasarHoverOpen || !popoverOpen(panel))
            return;

        event.preventDefault();
        delete panel.dataset.quasarHoverOpen;
        const first = panel.querySelector('[role="menuitem"]:not(:disabled)');
        if (first)
            first.focus();
    }, true);

    // Context menus: a right click, the menu key or Shift+F10 inside the region
    // opens the menu where the pointer is, or at the focused element. Text fields
    // keep the browser's own menu, which has copy and paste.
    //
    // Browsers that raise the event while the button is still down (Firefox and Safari on Linux and
    // macOS) would close the menu again when the button comes up, because a popover shown inside a
    // pointer press is light dismissed by its release. So the menu waits for the release.
    let pointerIsDown = false;
    for (const name of ['pointerdown', 'pointerup', 'pointercancel'])
        document.addEventListener(name, (event) => { pointerIsDown = event.type === 'pointerdown'; }, true);
    // A release can be lost (the window lost focus during the press), and a keyboard-origin context menu (the menu key,
    // Shift+F10) would then wait for a release that never comes. A key press or a lost focus means no press is in progress.
    document.addEventListener('keydown', () => { pointerIsDown = false; }, true);
    window.addEventListener('blur', () => { pointerIsDown = false; });

    document.addEventListener('contextmenu', (event) => {
        const target = event.target;
        const region = target instanceof Element ? target.closest('[data-quasar-context]') : null;
        if (!region || target.closest('input, textarea, select, [contenteditable="true"]'))
            return;

        // Without popovers there is no menu to show: the browser's own menu stays.
        const menu = hasPopovers ? document.getElementById(region.getAttribute('data-quasar-context')) : null;
        if (!(menu instanceof HTMLElement))
            return;

        event.preventDefault();
        let x = event.clientX;
        let y = event.clientY;
        if (!x && !y) {
            const box = target.getBoundingClientRect();
            x = box.left + 8;
            y = box.bottom;
        }

        const place = (left, top) => {
            menu.style.setProperty('--quasar-x', `${Math.max(4, left)}px`);
            menu.style.setProperty('--quasar-y', `${Math.max(4, top)}px`);
        };
        const open = () => {
            place(x, y);
            if (popoverOpen(menu))
                menu.hidePopover();
            menu.showPopover();

            // Keep the menu inside the window.
            const box = menu.getBoundingClientRect();
            place(x + Math.min(0, window.innerWidth - box.right - 4), y + Math.min(0, window.innerHeight - box.bottom - 4));
        };

        if (pointerIsDown) {
            const afterPress = () => {
                document.removeEventListener('pointerup', afterPress, true);
                document.removeEventListener('pointercancel', afterPress, true);
                setTimeout(open, 0);
            };
            document.addEventListener('pointerup', afterPress, true);
            document.addEventListener('pointercancel', afterPress, true);
        } else {
            open();
        }
    });

    // Choosing an item closes the whole chain of menus it sits in, not only the innermost one.
    document.addEventListener('click', (event) => {
        const item = event.target instanceof Element
            ? event.target.closest('[role="menuitem"]:not([data-quasar-submenu])')
            : null;
        if (!item)
            return;

        for (let menu = item.closest('[data-quasar-menu]'); menu; menu = menu.parentElement?.closest('[data-quasar-menu]')) {
            if (popoverOpen(menu))
                menu.hidePopover();
        }
    });

    // Touch tooltips: a long press shows the tooltip for a few seconds.
    let showTimer = 0;
    let hideTimer = 0;
    document.addEventListener('pointerdown', (event) => {
        document.querySelectorAll('.quasar-tip.is-touch-open').forEach((tip) => {
            if (!(event.target instanceof Node) || !tip.contains(event.target))
                tip.classList.remove('is-touch-open');
        });

        clearTimeout(showTimer);
        if (event.pointerType !== 'touch' || !(event.target instanceof Element))
            return;

        const tip = event.target.closest('.quasar-tip');
        if (!tip)
            return;

        showTimer = setTimeout(() => {
            tip.classList.add('is-touch-open');
            clearTimeout(hideTimer);
            hideTimer = setTimeout(() => tip.classList.remove('is-touch-open'), 3000);
        }, 450);
    });
    ['pointerup', 'pointercancel'].forEach((name) =>
        document.addEventListener(name, () => clearTimeout(showTimer)));
})();

// Small helpers used by the table: a text download and per-table view memory.
(function installTableHelpers() {
    window.quasarUi = window.quasarUi || {};

    // Saves text as a file. The link is clicked from a blob URL and released at once.
    window.quasarUi.downloadText = (name, text, type) => {
        const url = URL.createObjectURL(new Blob([text], { type }));
        const link = document.createElement('a');
        link.href = url;
        link.download = name;
        link.hidden = true;
        document.body.append(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    };

    // The host adds the panel's address in front of its own storage keys (quasar-configs.js, panelStorageKey), so two panels on
    // one origin do not share them. The saved table views use the same prefix: the same StateKey in two panels is two views.
    // The host's own page, served from the root, keeps the key as it is.
    const panelKey = (key) => new URL(document.baseURI).pathname === '/' ? key : document.baseURI + key;

    // Browser storage can be missing or blocked, so every call guards itself.
    window.quasarUi.readLocal = (key) => {
        try {
            return window.localStorage.getItem(panelKey(key));
        } catch {
            return null;
        }
    };

    window.quasarUi.writeLocal = (key, value) => {
        try {
            window.localStorage.setItem(panelKey(key), value);
        } catch {
            // Storage is full or blocked; the table simply does not remember.
        }
    };
})();

// Column resizing for tables that ask for it: drag the edge of a heading, or use the arrow keys on it.
(function installTableResize() {
    let drag = null;
    const minimum = 48;

    // The table's class attribute is written by Blazor, and a render that changes it (Dense, Hover, the narrow layout) writes it
    // whole, which would drop the classes added here while the widths set below stay. The state is also kept in a data attribute,
    // which Blazor never writes, and the classes are put back whenever the class attribute is rewritten.
    const resizedTables = new WeakSet();
    const keepResizedClasses = (table) => {
        table.setAttribute('data-quasar-resized', 'true');
        if (resizedTables.has(table))
            return;

        resizedTables.add(table);
        new MutationObserver(() => {
            if (!table.classList.contains('is-resized'))
                table.classList.add('is-resized');

            const grouped = table.querySelector('thead tr.quasar-table-groups') !== null;
            if (table.classList.contains('is-resized-auto') !== grouped)
                table.classList.toggle('is-resized-auto', grouped);
        }).observe(table, { attributes: true, attributeFilter: ['class'] });
    };

    // A fixed layout keeps the other columns where they are, so every heading gets its current width first.
    const freeze = (heading) => {
        const table = heading.closest('table');
        if (!table)
            return;

        table.classList.add('is-resized');
        keepResizedClasses(table);
        // A fixed layout takes the column widths from the first row only, and with a group heading row that row holds the
        // headings that span several columns, so a width set on a heading below them would do nothing. Such a table keeps
        // the automatic layout, where the widths pinned below hold in every row. The group row itself is not pinned: a width
        // on a heading that spans columns would stop one of its columns from getting narrower.
        const grouped = table.querySelector('thead tr.quasar-table-groups') !== null;
        table.classList.toggle('is-resized-auto', grouped);
        // Every width is measured before any is set: setting one moves the others.
        const measured = [];
        table.querySelectorAll(grouped ? 'thead tr:not(.quasar-table-groups) th' : 'thead th').forEach((cell) => {
            // A heading that is not drawn (hidden, or hidden by the narrow-window rules of its priority) measures nothing and
            // must not be pinned to the minimum: it would keep that width when the window grows again.
            if (!cell.hidden && cell.getClientRects().length > 0 && !cell.style.width)
                measured.push([cell, cell.getBoundingClientRect().width]);
        });
        measured.forEach(([cell, width]) => pinWidth(cell, width));
        fitGroupedTable(table);
    };

    // The automatic layout of a table with group headings scales every column to fit the table's own width, so a column
    // would not keep the width it was given. Such a table is given the width its columns add up to, and then each column
    // is as wide as it was set.
    const fitGroupedTable = (table) => {
        if (!table.classList.contains('is-resized-auto'))
            return;

        let total = 0;
        table.querySelectorAll('thead tr:not(.quasar-table-groups) th').forEach((cell) => {
            if (!cell.hidden && cell.getClientRects().length > 0)
                total += parseFloat(cell.style.width) || cell.getBoundingClientRect().width;
        });
        table.style.width = `${Math.round(total)}px`;
    };

    const pinWidth = (heading, width) => {
        const value = `${Math.max(minimum, Math.round(width))}px`;
        heading.style.width = value;
        heading.style.minWidth = value;
    };

    const setWidth = (heading, width) => {
        pinWidth(heading, width);
        const table = heading.closest('table');
        if (table)
            fitGroupedTable(table);
    };

    const isRtl = (element) => getComputedStyle(element).direction === 'rtl';

    document.addEventListener('pointerdown', (event) => {
        const handle = event.target instanceof Element ? event.target.closest('.quasar-table-resize') : null;
        const heading = handle ? handle.closest('th') : null;
        if (!handle || !heading || event.button !== 0)
            return;

        freeze(heading);
        drag = { heading, handle, pointer: event.pointerId, startX: event.clientX, startWidth: heading.getBoundingClientRect().width, flip: isRtl(heading) ? -1 : 1 };
        handle.setPointerCapture(event.pointerId);
        event.preventDefault();
    });

    document.addEventListener('pointermove', (event) => {
        if (drag && event.pointerId === drag.pointer)
            setWidth(drag.heading, drag.startWidth + (event.clientX - drag.startX) * drag.flip);
    });

    const finish = (event) => {
        if (drag && event.pointerId === drag.pointer)
            drag = null;
    };
    document.addEventListener('pointerup', finish);
    document.addEventListener('pointercancel', finish);

    document.addEventListener('keydown', (event) => {
        const handle = event.target instanceof Element ? event.target.closest('.quasar-table-resize') : null;
        const heading = handle ? handle.closest('th') : null;
        if (!heading || event.altKey || (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight'))
            return;

        event.preventDefault();
        freeze(heading);
        // A key the mirroring already swapped (the heading is reorderable) is not swapped twice.
        const step = (event.shiftKey ? 50 : 10) * (event.key === 'ArrowRight' ? 1 : -1) * (isRtl(heading) && event.quasarMirrored !== true ? -1 : 1);
        setWidth(heading, heading.getBoundingClientRect().width + step);
    });
})();

// Cell-to-cell keyboard movement for tables that set data-quasar-cellnav on their wrapper. The wrapper is one tab
// stop. From there the arrow keys, Home, End, PageUp and PageDown move between cells, Enter or F2 goes into the
// cell, and Escape comes back out to it. Delegated from the document, so it needs no interop.
(function installCellNavigation() {
    const visible = (element) => !element.hidden && element.getClientRects().length > 0;
    const rowsOf = (host) => Array.from(host.querySelectorAll('tr')).filter((row) => visible(row) && !row.classList.contains('quasar-window-spacer'));
    const cellsOf = (row) => Array.from(row.children).filter((cell) =>
        (cell.tagName === 'TD' || cell.tagName === 'TH') && visible(cell) && !cell.classList.contains('quasar-window-spacer'));
    const isRtl = (element) => getComputedStyle(element).direction === 'rtl';
    const inner = 'button, a[href], input:not([type="hidden"]), select, textarea, [tabindex]:not([tabindex="-1"])';
    // An open popover (a menu) or a click-opened tooltip inside the cell, around the target, closes on Escape itself; the
    // tooltip script runs after this one, so its open mark is still there. (A table that sits in a popover is not one.)
    const escapeClosesPopup = (target, cell) => {
        let popover = null;
        try {
            popover = target.closest(':popover-open');
        } catch { /* a browser without :popover-open has no popover to close */ }

        const tip = target.closest('.quasar-tip[data-quasar-tip-open]');
        return (popover !== null && cell.contains(popover)) || (tip !== null && cell.contains(tip));
    };

    const focusCell = (host, cell) => {
        host.querySelectorAll('[data-quasar-cell-active]').forEach((previous) => {
            previous.removeAttribute('data-quasar-cell-active');
            previous.tabIndex = -1;
        });
        cell.tabIndex = 0;
        cell.setAttribute('data-quasar-cell-active', '');
        cell.focus();
    };

    // A windowed table draws only the rows (or record columns) in view, so a key can name an item that is not in the page
    // yet. The table marks itself with data-quasar-win-count (how many items there are) and data-quasar-win-axis. The
    // keys then scroll the item into view, wait for the table to draw it (a server table may have to fetch it first), and
    // focus the cell there. Items that are already drawn are reached the ordinary way.
    const windowOf = (host) => {
        const table = host.querySelector('table[data-quasar-win-count]');
        if (!table)
            return null;

        const total = Number(table.getAttribute('data-quasar-win-count'));
        return Number.isFinite(total) && total > 0 ? { table, total, axis: table.getAttribute('data-quasar-win-axis') === 'x' ? 'x' : 'y' } : null;
    };

    const itemIndex = (win, element) => win.axis === 'y'
        ? Number(element.getAttribute('data-quasar-win-index'))
        : Number(element.getAttribute('aria-colindex')) - 2;

    // Indexes of the items drawn with their data (a placeholder is a row still being fetched).
    const drawnItems = (win) => Array.from(win.table.querySelectorAll(win.axis === 'y'
        ? 'tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)'
        : 'thead th[data-quasar-win-index]')).map((element) => itemIndex(win, element));

    const pause = () => new Promise((resolve) => requestAnimationFrame(() => setTimeout(resolve, 50)));

    // Scrolls until the item is drawn, then focuses the cell. Gives up after a few seconds; the reader's own scroll wins
    // when they scroll or move focus in the meantime.
    const reachItem = async (host, win, cell, targetIndex, columnIndex) => {
        const scroller = host.querySelector('.quasar-table-viewport') ?? host;
        const row = cell.parentElement;
        const startFocus = document.activeElement;
        const rtl = isRtl(scroller);
        const deadline = performance.now() + 5000;

        while (performance.now() < deadline) {
            if (document.activeElement !== startFocus && document.activeElement !== document.body)
                return;

            let found;
            if (win.axis === 'y') {
                found = win.table.querySelector('tbody tr[data-quasar-win-index="' + CSS.escape(String(targetIndex)) + '"]:not(.quasar-table-placeholder)');
                if (found) {
                    const list = cellsOf(found);
                    found = list[Math.min(Math.max(columnIndex, 0), list.length - 1)] ?? null;
                }
            } else {
                found = row.querySelector('[aria-colindex="' + CSS.escape(String(targetIndex + 2)) + '"]');
            }

            if (found) {
                focusCell(host, found);
                found.scrollIntoView({ block: 'nearest', inline: 'nearest' });
                return;
            }

            const drawn = drawnItems(win);
            if (drawn.length > 0) {
                const first = Math.min(...drawn);
                const last = Math.max(...drawn);
                const items = win.table.querySelectorAll(win.axis === 'y'
                    ? 'tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)'
                    : 'thead th[data-quasar-win-index]');
                let size = 0;
                items.forEach((item) => { const box = item.getBoundingClientRect(); size += win.axis === 'y' ? box.height : box.width; });
                size = items.length > 0 && size > 0 ? size / items.length : 40;

                let delta = 0;
                if (targetIndex > last)
                    delta = (targetIndex - last) * size;
                else if (targetIndex < first)
                    delta = -(first - targetIndex) * size;

                if (delta !== 0) {
                    // At most a few screens at a time, so the table gets to draw on the way and the estimate is corrected.
                    const view = win.axis === 'y' ? scroller.clientHeight : scroller.clientWidth;
                    delta = Math.sign(delta) * Math.min(Math.abs(delta), Math.max(view, size) * 20);
                    if (win.axis === 'y')
                        scroller.scrollTop += delta;
                    else
                        scroller.scrollLeft += delta * (rtl ? -1 : 1);
                }
            }

            await pause();
        }
    };

    // Whether a row (axis y) or cell (axis x) is one of the items, as opposed to a heading or totals row or column around
    // them. Such a row or cell has no item number, or one past the last item (a record table's totals column).
    const isItem = (win, element) => {
        const attribute = win.axis === 'y' ? 'data-quasar-win-index' : 'aria-colindex';
        if (!element || !element.hasAttribute(attribute))
            return false;
        const index = itemIndex(win, element);
        return Number.isFinite(index) && index >= 0 && index < win.total;
    };

    // The item a row (axis y) or a cell (axis x) stands for. The heading row or row heading right before the items counts
    // as -1 and the totals row or column right after them as the item count, so an arrow key from there goes to the first
    // or last item wherever the table is scrolled. NaN for anything else, which then moves the ordinary way.
    const placeOf = (win, rows, row, cell, cells) => {
        const own = win.axis === 'y' ? row : cell;
        if (own.hasAttribute(win.axis === 'y' ? 'data-quasar-win-index' : 'aria-colindex'))
            return itemIndex(win, own);

        const list = win.axis === 'y' ? rows : cells;
        const index = list.indexOf(own);
        if (isItem(win, list[index + 1]))
            return -1;
        return win.axis === 'y' && isItem(win, list[index - 1]) ? win.total : NaN;
    };

    // True when the key names an item that is not drawn and the move has been started.
    const moveInWindow = (event, host, win, row, cell, cells, column, flip) => {
        const drawn = drawnItems(win);
        if (drawn.length === 0)
            return false;

        const first = Math.min(...drawn);
        const last = Math.max(...drawn);
        const lastItem = win.total - 1;
        const rows = win.axis === 'y' ? rowsOf(host) : [];
        let target = null;
        let columnIndex = column;

        // The first and last row of the grid (Ctrl+Home, Ctrl+End) or cell of the row (Home, End on a record table). A
        // heading or totals row or column at that end is always drawn and is reached the ordinary way; an item at that end
        // may need scrolling to. Neither depends on where the key was pressed.
        const toEnd = win.axis === 'y'
            ? (event.ctrlKey && (event.key === 'Home' || event.key === 'End'))
            : (!event.ctrlKey && (event.key === 'Home' || event.key === 'End'));
        if (toEnd) {
            const ends = win.axis === 'y' ? rows : cells;
            if (event.key === 'Home' && isItem(win, ends[0])) {
                target = 0;
            } else if (event.key === 'End' && isItem(win, ends[ends.length - 1])) {
                target = lastItem;
                if (win.axis === 'y')
                    columnIndex = Number.MAX_SAFE_INTEGER;
            }
        } else {
            const current = placeOf(win, rows, row, cell, cells);
            if (!Number.isFinite(current))
                return false;

            // Moving further out from a heading or totals row stays on the drawn rows (the ordinary way below).
            if ((current < 0 && (event.key === 'ArrowUp' || event.key === 'PageUp'))
                || (current > lastItem && (event.key === 'ArrowDown' || event.key === 'PageDown')))
                return false;

            if (win.axis === 'y') {
                switch (event.key) {
                    case 'ArrowDown': target = current + 1; break;
                    case 'ArrowUp': target = current - 1; break;
                    case 'PageDown': target = Math.min(current + 10, lastItem); break;
                    case 'PageUp': target = Math.max(current - 10, 0); break;
                    default: return false;
                }
            } else {
                switch (event.key) {
                    case 'ArrowRight': target = current + flip; break;
                    case 'ArrowLeft': target = current - flip; break;
                    default: return false;
                }
            }
        }

        if (target === null || target < 0 || target > lastItem || (target >= first && target <= last))
            return false;

        event.preventDefault();
        void reachItem(host, win, cell, target, columnIndex);
        return true;
    };

    document.addEventListener('keydown', (event) => {
        const target = event.target;
        if (!(target instanceof Element) || event.altKey || event.metaKey)
            return;

        const host = target.closest('[data-quasar-cellnav]');
        if (!host)
            return;

        // The wrapper itself is the tab stop: the first arrow key moves into the cells.
        if (target === host) {
            if (['ArrowDown', 'ArrowUp', 'ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) {
                const first = rowsOf(host).flatMap(cellsOf)[0];
                if (first) {
                    event.preventDefault();
                    focusCell(host, first);
                }
            }

            return;
        }

        const cell = target.closest('td, th');
        if (!cell || !host.contains(cell))
            return;

        // Inside a cell, Escape goes back to the cell; the keys of the control stay with the control. Escape that the control
        // already used (it closed a suggestion list) or that belongs to an open menu, popover or click-opened tooltip there
        // closes only that popup.
        if (target !== cell) {
            if (event.key === 'Escape' && !event.defaultPrevented && !escapeClosesPopup(target, cell)) {
                event.preventDefault();
                focusCell(host, cell);
            }

            return;
        }

        const row = cell.parentElement;
        const rows = rowsOf(host);
        const rowIndex = rows.indexOf(row);
        const cells = cellsOf(row);
        const column = cells.indexOf(cell);
        // A key the mirroring below already swapped (a reorderable heading in a right-to-left page) is not swapped twice.
        const flip = isRtl(cell) && event.quasarMirrored !== true ? -1 : 1;
        const win = windowOf(host);
        if (win && moveInWindow(event, host, win, row, cell, cells, column, flip))
            return;

        let next;

        const inRow = (r, index) => {
            const list = cellsOf(r);
            return list[Math.min(Math.max(index, 0), list.length - 1)] ?? null;
        };

        switch (event.key) {
            case 'ArrowRight': next = inRow(row, column + flip); break;
            case 'ArrowLeft': next = inRow(row, column - flip); break;
            case 'ArrowDown': next = rows[rowIndex + 1] ? inRow(rows[rowIndex + 1], column) : null; break;
            case 'ArrowUp': next = rows[rowIndex - 1] ? inRow(rows[rowIndex - 1], column) : null; break;
            case 'PageDown': next = inRow(rows[Math.min(rowIndex + 10, rows.length - 1)], column); break;
            case 'PageUp': next = inRow(rows[Math.max(rowIndex - 10, 0)], column); break;
            case 'Home': next = event.ctrlKey ? inRow(rows[0], 0) : inRow(row, 0); break;
            case 'End': next = event.ctrlKey ? inRow(rows[rows.length - 1], Number.MAX_SAFE_INTEGER) : inRow(row, Number.MAX_SAFE_INTEGER); break;
            case 'Enter':
            case 'F2': {
                const control = cell.querySelector(inner);
                if (control instanceof HTMLElement) {
                    event.preventDefault();
                    control.focus();
                }

                return;
            }

            default:
                return;
        }

        event.preventDefault();
        if (next)
            focusCell(host, next);
    });

    // A click on a cell, or on text or a picture inside it, makes it the active one, so the keys continue from where the
    // pointer was. A click on a control inside the cell is left alone. Only a control inside the cell counts: the table
    // wrapper and the active cell can take focus too, and a click inside them is still a click on the cell.
    document.addEventListener('click', (event) => {
        const target = event.target;
        const host = target instanceof Element ? target.closest('[data-quasar-cellnav]') : null;
        const cell = host && target instanceof Element ? target.closest('td, th') : null;
        if (!host || !cell || !host.contains(cell) || cell.classList.contains('quasar-window-spacer'))
            return;

        const control = target === cell ? null : target.closest(inner);
        if (control && control !== cell && cell.contains(control))
            return;

        focusCell(host, cell);
    });
})();

// Windowing for long tables: the table draws only the rows (or record columns) in view. This reports how far a scroll
// container has scrolled and how big it is, measures the items that are drawn, and shifts the scroll position when the
// measurements move the content under the reader's eyes. One watcher per table, and no per-row work.
(function installWindowing() {
    window.quasarUi = window.quasarUi || {};
    const watchers = new Map();

    const sizeOf = (element, axis) => axis === 'x' ? element.clientWidth : element.clientHeight;
    const offsetOf = (element, axis) => axis === 'x' ? Math.abs(element.scrollLeft) : element.scrollTop;

    const detach = (id) => {
        const watcher = watchers.get(id);
        if (!watcher)
            return;

        watcher.element.removeEventListener('scroll', watcher.onScroll);
        watcher.observer.disconnect();
        watcher.mutations.disconnect();
        if (watcher.frame)
            cancelAnimationFrame(watcher.frame);

        // A report still in flight must not schedule another frame for a table that is gone.
        watcher.closed = true;
        watchers.delete(id);
    };

    window.quasarUi.windows = {
        attach(id, axis, reference) {
            detach(id);
            const element = document.getElementById(id);
            if (!element)
                return;

            const horizontal = axis === 'x';
            const watcher = { element, frame: 0, observer: null, mutations: null, schedule: null, onScroll: null, busy: false, pending: false, anchor: null };

            // The first item in view, and how far it sits from the edge. When the table draws other items and the content
            // moves, the scroll position is put back so that item stays where the reader sees it. The mutation observer
            // runs before the next paint, so nothing visibly jumps.
            const capture = () => {
                const box = element.getBoundingClientRect();
                const edge = horizontal ? box.left : box.top;
                for (const item of element.querySelectorAll('[data-quasar-win-index]')) {
                    const rect = item.getBoundingClientRect();
                    if ((horizontal ? rect.right : rect.bottom) > edge + 1) {
                        watcher.anchor = { index: item.getAttribute('data-quasar-win-index'), offset: (horizontal ? rect.left : rect.top) - edge };
                        return;
                    }
                }

                watcher.anchor = null;
            };

            const restore = () => {
                const anchor = watcher.anchor;
                if (!anchor)
                    return;

                // The index was read from the page, where cell markup could also have written the attribute: escaped, so an
                // odd value cannot make the selector throw and stop the scroll anchoring.
                const item = element.querySelector('[data-quasar-win-index="' + CSS.escape(String(anchor.index)) + '"]');
                if (!item)
                    return;

                const box = element.getBoundingClientRect();
                const rect = item.getBoundingClientRect();
                const delta = ((horizontal ? rect.left : rect.top) - (horizontal ? box.left : box.top)) - anchor.offset;
                if (Math.abs(delta) < 1)
                    return;

                if (horizontal)
                    element.scrollLeft += delta * (getComputedStyle(element).direction === 'rtl' ? -1 : 1);
                else
                    element.scrollTop += delta;
            };

            // One report in flight at a time, so a fast scroll on a slow connection does not queue up round trips.
            const report = () => {
                watcher.frame = 0;
                if (watcher.busy) {
                    watcher.pending = true;
                    return;
                }

                watcher.busy = true;
                reference.invokeMethodAsync('OnWindowScroll', offsetOf(element, axis), sizeOf(element, axis))
                    .catch(() => { /* the table is gone */ })
                    .finally(() => {
                        watcher.busy = false;
                        if (watcher.pending && !watcher.closed) {
                            watcher.pending = false;
                            watcher.schedule();
                        }
                    });
            };

            watcher.schedule = () => {
                if (!watcher.frame && !watcher.closed)
                    watcher.frame = requestAnimationFrame(report);
            };
            watcher.onScroll = () => {
                capture();
                watcher.schedule();
            };
            watcher.observer = new ResizeObserver(watcher.schedule);
            watcher.observer.observe(element);
            watcher.mutations = new MutationObserver(restore);
            watcher.mutations.observe(element, { childList: true, subtree: true });
            element.addEventListener('scroll', watcher.onScroll, { passive: true });
            watchers.set(id, watcher);
            capture();
            report();
        },

        detach,

        // The sizes of the drawn items, as a flat list of index, size, index, size. Placeholders are not measured.
        measure(id, axis) {
            const element = document.getElementById(id);
            if (!element || sizeOf(element, axis) === 0)
                return [];

            const result = [];
            element.querySelectorAll('[data-quasar-win-index]:not(.quasar-table-placeholder)').forEach((item) => {
                const rect = item.getBoundingClientRect();
                result.push(Number(item.getAttribute('data-quasar-win-index')), axis === 'x' ? rect.width : rect.height);
            });
            return result;
        },
    };
})();

// Right-to-left keyboard: a control that moves with the left and right arrow keys marks its key root with
// data-quasar-mirror-keys. When the page around it really is right to left (the computed direction, not the language),
// the two arrow keys are swapped before the control sees them, so "right" always means "towards the next item on
// screen". Typing in a field, menus and slide content keep their own keys.
(function installKeyMirroring() {
    const swapped = { ArrowLeft: 'ArrowRight', ArrowRight: 'ArrowLeft' };
    const own = 'input:not([type="radio"]):not([type="checkbox"]):not([type="button"]), textarea, select, [contenteditable="true"], [data-quasar-menu], [popover], .quasar-carousel-slide, .quasar-tree-label';

    document.addEventListener('keydown', (event) => {
        // Only a real key press is swapped. The copy sent below is not trusted, so it is not swapped again.
        if (!event.isTrusted || !(event.key in swapped) || !(event.target instanceof Element))
            return;

        const host = event.target.closest('[data-quasar-mirror-keys]');
        if (!host || event.target.closest(own) || getComputedStyle(host).direction !== 'rtl')
            return;

        event.stopImmediatePropagation();
        event.preventDefault();
        const copy = new KeyboardEvent('keydown', {
            key: swapped[event.key],
            code: swapped[event.key],
            bubbles: true,
            cancelable: true,
            ctrlKey: event.ctrlKey,
            shiftKey: event.shiftKey,
            altKey: event.altKey,
            metaKey: event.metaKey,
            repeat: event.repeat,
        });
        // The copy already says "towards the next item on screen". Script listeners that turn the arrow keys round for
        // a right-to-left page themselves (cell movement, column resizing) read this mark and do not turn them again.
        copy.quasarMirrored = true;
        event.target.dispatchEvent(copy);
    }, true);
})();

// Moving a column with the keyboard: Alt and the arrow on a heading that can be moved (data-quasar-move-keys). Alt and Left or
// Right is also the browser's Back and Forward, so the key is taken from the browser here; the table's own handler still
// moves the column. A key typed in a box inside the heading (the filter) is not a request to move the column and does not
// reach the table's handler, and keeps its own meaning.
(function installColumnMoveKeys() {
    const arrows = new Set(['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown']);

    document.addEventListener('keydown', (event) => {
        if (!event.altKey || !arrows.has(event.key) || !(event.target instanceof Element))
            return;

        const heading = event.target.closest('[data-quasar-move-keys]');
        if (!heading)
            return;

        if (event.target.closest('input, select, textarea'))
            event.stopPropagation();
        else
            event.preventDefault();
    }, true);
})();

/* Row click isolation for tables. A row of a table with OnRowClick carries data-quasar-row-click. A click inside it raises
   a quasarrowclick event on the row, which the table listens for through the onquasarrowclick attribute on the row,
   unless the click started in an interactive element of the row or ended a text selection. Only the elements in the
   list below are skipped by themselves; any other element that must not count as a row click carries
   data-quasar-no-row-click. */
(() => {
    if (window.__quasarRowClickInstalled) {
        return;
    }

    window.__quasarRowClickInstalled = true;

    const interactive = [
        'a[href]', 'button', 'input', 'select', 'textarea', 'label', 'summary', 'dialog', '[popover]',
        '[contenteditable=""]', '[contenteditable="true"]',
        '[role="button"]', '[role="link"]', '[role="menu"]', '[role="menuitem"]', '[role="menuitemcheckbox"]', '[role="menuitemradio"]',
        '[role="checkbox"]', '[role="radio"]', '[role="switch"]', '[role="tab"]', '[role="option"]', '[role="listbox"]', '[role="dialog"]',
        '[data-quasar-no-row-click]',
    ].join(',');

    document.addEventListener('click', (event) => {
        const target = event.target instanceof Element ? event.target : null;
        if (!target) {
            return;
        }

        const row = target.closest('tr[data-quasar-row-click]');
        if (!row) {
            return;
        }

        // An interactive element between the target and the row means the click was meant for that element.
        const hit = target.closest(interactive);
        if (hit && row.contains(hit)) {
            return;
        }

        // Selecting text in a row to copy it is not a click on the row.
        const selection = window.getSelection ? window.getSelection() : null;
        if (selection && !selection.isCollapsed && selection.toString().length > 0
            && (row.contains(selection.anchorNode) || row.contains(selection.focusNode))) {
            return;
        }

        row.dispatchEvent(new CustomEvent('quasarrowclick', { bubbles: true, composed: true }));
    });
})();

// Menus and popovers: open state reporting, type-ahead and the tooltip click toggle. Everything here is added beside the
// existing behaviour as new functions and document listeners. Without this block the menu and popover still open, close
// and move focus as before; they lose only Open/OpenChanged, lazy items and type-ahead.
(function installMenuOpenState() {
    const resetAfter = 500;

    // Popover id -> the .NET observer to tell when it opens or closes. Filled only for popovers a component
    // listens to (OpenChanged has a handler, or the menu is lazy), so other popovers cost nothing.
    const observers = new Map();
    // Menu -> the lowercase texts of its items, read once and dropped when the menu opens or closes.
    const itemTexts = new WeakMap();
    let buffer = '';
    let bufferMenu = null;
    // A space that was typed as text, so its release must not activate the focused item even after the buffer has reset.
    let spaceTyped = false;
    let timer = 0;

    // Items of this menu only: a submenu keeps its own items.
    const popoverItems = (menu) =>
        Array.from(menu.querySelectorAll('[role="menuitem"]:not(:disabled)'))
            .filter((item) => item.closest('[data-quasar-menu]') === menu);

    // The text a user sees and types against: an icon drawn from a font ligature is not part of it.
    const visibleText = (node) => {
        let text = '';
        for (const child of node.childNodes) {
            if (child.nodeType === Node.TEXT_NODE)
                text += child.textContent;
            else if (child.nodeType === Node.ELEMENT_NODE && !child.matches('.quasar-icon, [aria-hidden="true"]'))
                text += visibleText(child);
        }

        return text;
    };

    // Texts are read when a typed run starts and kept for the run (it ends after half a second), so an item whose text
    // changed while the menu stayed open is picked up by the next run.
    const textsOf = (menu, list, fresh) => {
        const known = itemTexts.get(menu);
        if (!fresh && known && known.length === list.length)
            return known;

        const texts = list.map((item) => visibleText(item).trim().toLocaleLowerCase());
        itemTexts.set(menu, texts);
        return texts;
    };

    // Called by QuasarOpenObserver: start (reference) or stop (null) telling .NET about this popover. Starting
    // answers whether the popover is already open, so a first open that came before this call is not lost.
    window.quasarUi.menuObserve = (id, reference) => {
        if (!reference) {
            observers.delete(id);
            return false;
        }

        observers.set(id, reference);
        const panel = document.getElementById(id);
        return panel instanceof HTMLElement && window.quasarUi.isPopoverOpen(panel);
    };

    // Opens or closes a popover from code (Open="true" / Open="false"). Answers whether it is open afterwards, so the
    // component can tell the page when the browser refused: null when there is no such popover.
    window.quasarUi.setPopoverOpen = (id, open) => {
        const panel = document.getElementById(id);
        if (!(panel instanceof HTMLElement))
            return null;

        try {
            const isOpen = panel.matches(':popover-open');
            if (open && !isOpen)
                panel.showPopover();
            else if (!open && isOpen)
                panel.hidePopover();
        } catch {
            // A popover that is not connected, or whose trigger is disabled, cannot be shown: the answer below says so.
        }

        return window.quasarUi.isPopoverOpen(panel);
    };

    // Items of a lazy menu arrive after it opened, so the first one gets focus here.
    window.quasarUi.menuFocusFirst = (id) => {
        const menu = document.getElementById(id);
        if (!(menu instanceof HTMLElement) || !window.quasarUi.isPopoverOpen(menu) || menu.dataset.quasarHoverOpen)
            return;

        itemTexts.delete(menu);
        const first = popoverItems(menu)[0];
        if (first)
            first.focus();
    };

    // The toggle event does not bubble, so listen while it is captured. This is a second listener beside the one
    // that already sets aria-expanded and moves focus; it only reports and tidies up.
    document.addEventListener('toggle', (event) => {
        const panel = event.target;
        if (!(panel instanceof HTMLElement))
            return;

        const open = event.newState === 'open';
        itemTexts.delete(panel);

        // A lazy menu drops its items when it closes. Focus inside it would fall to the page, so it goes back to the trigger.
        if (!open && panel.hasAttribute('data-quasar-lazy') && panel.contains(document.activeElement)) {
            const trigger = window.quasarUi.popoverOwner(panel);
            if (trigger instanceof HTMLElement)
                trigger.focus();
        }

        const reference = observers.get(panel.id);
        if (reference)
            reference.invokeMethodAsync('OnToggled', open).catch(() => { /* the component is gone */ });
    }, true);

    // Type-ahead in menus: typing letters moves focus to the next enabled item whose text starts with them.
    // Typing the same letter again steps through the items that start with it. The typed text resets after half a second.
    document.addEventListener('keydown', (event) => {
        if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || typeof event.key !== 'string' || event.key.length !== 1)
            return;

        const target = event.target;
        if (!(target instanceof Element) || target.closest('input, textarea, select, [contenteditable="true"]'))
            return;

        const menu = target.closest('[data-quasar-menu]');
        if (!menu)
            return;

        // The typed text belongs to one menu: typing in another menu starts again.
        if (bufferMenu !== menu) {
            buffer = '';
            bufferMenu = menu;
        }

        // A space with nothing typed activates the focused item, as it always did.
        if (event.key === ' ' && buffer === '')
            return;

        const list = popoverItems(menu);
        if (list.length === 0)
            return;

        const fresh = buffer === '';
        clearTimeout(timer);
        timer = setTimeout(() => { buffer = ''; }, resetAfter);
        buffer += event.key.toLocaleLowerCase();

        // One letter typed over and over cycles; several different letters narrow the match. A first letter moves to the
        // next item that starts with it, so pressing it again after a pause steps on.
        const cycling = buffer.length > 1 && [...buffer].every((letter) => letter === buffer[0]);
        const needle = cycling ? buffer[0] : buffer;
        const texts = textsOf(menu, list, fresh);
        const current = list.indexOf(document.activeElement);
        const begin = cycling || buffer.length === 1 ? current + 1 : Math.max(current, 0);

        // A space typed while text is being typed belongs to the text, found or not, and never activates the item.
        if (event.key === ' ') {
            spaceTyped = true;
            event.preventDefault();
        }

        for (let step = 0; step < list.length; step++) {
            const index = (begin + step) % list.length;
            if (texts[index].startsWith(needle)) {
                event.preventDefault();
                list[index].focus();
                return;
            }
        }
    });

    // A button also activates when the space key is released; while text is being typed that must not happen.
    document.addEventListener('keyup', (event) => {
        if (event.key !== ' ' || !spaceTyped)
            return;

        spaceTyped = false;
        if (event.target instanceof Element && event.target.closest('[data-quasar-menu]'))
            event.preventDefault();
    });
})();

// Tooltip ShowOnClick (QuasarTooltip): a click or tap on a tip marked data-quasar-tip-click toggles it. The open state
// is an attribute that Blazor never renders, so a re-render of the tooltip does not drop it, and the stylesheet keeps
// the hover and focus rules from showing a click-only tip. The long-press code above is not involved.
// Every tooltip with text, click or not, also describes the wrapped control that takes focus: the component puts
// aria-describedby on its wrapper, which is not the element a screen reader is on, so the text's id is added to the
// control's own aria-describedby here.
(function installTooltipClickToggle() {
    const open = 'data-quasar-tip-open';
    const tipSelector = '.quasar-tip[data-quasar-tip-click]';
    const anyTip = '.quasar-tip';
    // Only elements that can really take focus: a disabled control, a hidden input, or anything hidden, inert or inside
    // the tooltip text cannot, so it never takes the tab stop from the wrapper.
    const focusable = 'a[href], button:not(:disabled), input:not([type="hidden"]):not(:disabled), select:not(:disabled), '
        + 'textarea:not(:disabled), summary, [tabindex]:not([tabindex="-1"]), [contenteditable="true"]';
    const stripped = 'data-quasar-tip-stripped';

    // The tips a click opened, so a press elsewhere or Escape looks at these and not at the whole page.
    const opened = new Set();
    // Tip -> the element that carries aria-expanded: the wrapped control when it can take focus, the wrapper when the
    // component drew it as the button, or null.
    const controls = new WeakMap();
    // Tip -> { control, id }: the wrapped control that was given the tip text's id in its aria-describedby, so a screen
    // reader reads the text on the control that has focus, and it is taken back when the control changes or the tip goes.
    const described = new WeakMap();

    const setAttr = (element, name, value) => {
        if (element.getAttribute(name) !== value)
            element.setAttribute(name, value);
    };

    const removeAttr = (element, name) => {
        if (element.hasAttribute(name))
            element.removeAttribute(name);
    };

    const describe = (tip, control) => {
        const before = described.get(tip);
        const text = tip.querySelector(':scope > .quasar-tip-text');
        const id = text && text.id ? text.id : null;
        if (before && (before.control !== control || before.id !== id)) {
            const ids = (before.control.getAttribute('aria-describedby') || '').split(/\s+/).filter((part) => part && part !== before.id);
            if (ids.length > 0)
                setAttr(before.control, 'aria-describedby', ids.join(' '));
            else
                removeAttr(before.control, 'aria-describedby');
            described.delete(tip);
        }

        if (!control || control === tip || !id)
            return;

        const ids = (control.getAttribute('aria-describedby') || '').split(/\s+/).filter((part) => part);
        if (!ids.includes(id)) {
            ids.push(id);
            setAttr(control, 'aria-describedby', ids.join(' '));
        }

        described.set(tip, { control, id });
    };

    const canFocus = (element) => !element.closest('.quasar-tip-text, [hidden], [inert]')
        && (typeof element.checkVisibility !== 'function' || element.checkVisibility());

    // The first wrapped element that can really take focus, or null.
    const firstFocusable = (tip) => {
        for (const candidate of tip.querySelectorAll(focusable)) {
            if (canFocus(candidate))
                return candidate;
        }

        return null;
    };

    // What the user sees: Visible="false" (is-off) keeps it closed; Visible="true" (is-open) or a click opens it.
    const isShown = (tip) => !tip.classList.contains('is-off')
        && (tip.classList.contains('is-open') || tip.hasAttribute(open));

    // A wrapped control with a popup of its own (a menu trigger, a button with Expanded) owns aria-expanded: the tooltip leaves
    // it alone and only writes the state on controls it marked as its own.
    const ownMark = 'data-quasar-tip-expanded';
    const ownsExpanded = (control) => control.hasAttribute('aria-haspopup')
        || (control.hasAttribute('aria-expanded') && !control.hasAttribute(ownMark));

    const sync = (tip) => {
        const control = controls.get(tip);
        if (!control)
            return;

        if (control !== tip && !control.hasAttribute(ownMark) && ownsExpanded(control))
            return;

        if (control !== tip)
            setAttr(control, ownMark, '');

        setAttr(control, 'aria-expanded', isShown(tip) ? 'true' : 'false');
    };

    // A wrapped control that can take focus (a button, a link) stays the only tab stop: the wrapper, which the component
    // draws as a tab stop with the button role, gives both up, and the control carries the expanded state instead. When no
    // wrapped control can take focus (it is disabled or hidden, or became so), the wrapper is the button again.
    const adopt = (tip) => {
        // A tip without text controls nothing, so nothing announces it as expandable.
        if (!tip.querySelector(':scope > .quasar-tip-text')) {
            release(tip);
            return null;
        }

        const control = firstFocusable(tip);
        const previous = controls.get(tip);
        if (previous && previous !== tip && previous !== control && previous.hasAttribute(ownMark)) {
            removeAttr(previous, 'aria-expanded');
            removeAttr(previous, ownMark);
        }

        if (control) {
            if (tip.hasAttribute('role') || tip.hasAttribute('tabindex'))
                setAttr(tip, stripped, '');

            removeAttr(tip, 'tabindex');
            removeAttr(tip, 'role');
            removeAttr(tip, 'aria-expanded');
        } else if (tip.hasAttribute(stripped)) {
            removeAttr(tip, stripped);
            setAttr(tip, 'tabindex', '0');
            setAttr(tip, 'role', 'button');
        }

        const carrier = control ?? (tip.hasAttribute('role') ? tip : null);
        controls.set(tip, carrier);
        describe(tip, control);
        sync(tip);
        return carrier;
    };

    // The tip stopped being a click tip: the script's attributes and state go.
    function release(tip) {
        const control = controls.get(tip);
        if (control && control !== tip && control.hasAttribute(ownMark)) {
            removeAttr(control, 'aria-expanded');
            removeAttr(control, ownMark);
        }

        describe(tip, null);
        controls.delete(tip);
        opened.delete(tip);
        removeAttr(tip, open);
        removeAttr(tip, stripped);
    }

    const setOpen = (tip, value) => {
        if (value) {
            setAttr(tip, open, '');
            opened.add(tip);
        } else {
            removeAttr(tip, open);
            opened.delete(tip);
        }

        if (!controls.has(tip))
            adopt(tip);
        else
            sync(tip);
    };

    const toggle = (tip) => setOpen(tip, !tip.hasAttribute(open));

    // A click tip is adopted; any other tip only describes its wrapped control (none when it has no text).
    const refresh = (tip) => {
        if (tip.matches(tipSelector))
            adopt(tip);
        else
            describe(tip, tip.querySelector(':scope > .quasar-tip-text') ? firstFocusable(tip) : null);
    };

    // The tips an added node is, holds or sits inside.
    const collect = (node, found) => {
        if (node.matches(anyTip))
            found.add(node);

        for (const tip of node.querySelectorAll(anyTip))
            found.add(tip);

        const host = node.parentElement ? node.parentElement.closest(anyTip) : null;
        if (host)
            found.add(host);
    };

    // Tips that Blazor draws or changes after the page loaded are handled as the change arrives: only tips themselves are
    // kept, never a queue of every added node, so a hidden tab (where animation frames do not run) holds nothing.
    // Attribute changes cover ShowOnClick turned on or off, Visible (the is-open and is-off classes, and aria-expanded that
    // Blazor writes back), and a wrapped control that becomes disabled or hidden. Writes here only happen when a value
    // changes, so the observer does not wake itself.
    const startAdopting = () => {
        for (const tip of document.querySelectorAll(anyTip))
            refresh(tip);

        new MutationObserver((mutations) => {
            const found = new Set();
            for (const mutation of mutations) {
                if (mutation.type === 'childList') {
                    for (const node of mutation.addedNodes) {
                        if (node instanceof Element)
                            collect(node, found);
                    }

                    continue;
                }

                const target = mutation.target;
                if (!(target instanceof Element))
                    continue;

                // A tip that stops being a click tip gives back what the click script set, then describes as any tip does.
                if (mutation.attributeName === 'data-quasar-tip-click' && target.classList.contains('quasar-tip')) {
                    if (!target.hasAttribute('data-quasar-tip-click'))
                        release(target);
                    found.add(target);
                    continue;
                }

                const tip = target.closest(anyTip);
                if (tip)
                    found.add(tip);
            }

            for (const tip of found) {
                if (tip.isConnected && tip.matches(anyTip))
                    refresh(tip);
            }
        }).observe(document.body, {
            childList: true,
            subtree: true,
            attributes: true,
            // aria-describedby too: Blazor writing a control's own description would drop the tip's id, which adopt restores
            // (it writes only when the id is missing, so its own write does not start another round).
            attributeFilter: ['data-quasar-tip-click', 'class', 'aria-expanded', 'aria-describedby', 'disabled', 'hidden', 'inert'],
        });
    };

    if (document.readyState === 'loading')
        document.addEventListener('DOMContentLoaded', startAdopting);
    else
        startAdopting();

    // A click inside the tooltip text itself leaves it as it is, so the text can be read and selected.
    document.addEventListener('click', (event) => {
        if (!(event.target instanceof Element))
            return;

        const tip = event.target.closest('.quasar-tip[data-quasar-tip-click]');
        if (!tip || event.target.closest('.quasar-tip-text'))
            return;

        toggle(tip);
    });

    // When the wrapper is the tab stop, Enter and Space on it do what a click does. (A wrapped button clicks by itself.)
    document.addEventListener('keydown', (event) => {
        if ((event.key !== 'Enter' && event.key !== ' ') || event.defaultPrevented)
            return;

        const tip = event.target instanceof Element ? event.target.closest('.quasar-tip[data-quasar-tip-click]') : null;
        if (tip && event.target === tip) {
            event.preventDefault();
            toggle(tip);
        }
    });

    // A press anywhere else closes the tips that a click opened.
    document.addEventListener('pointerdown', (event) => {
        for (const tip of opened) {
            if (!tip.isConnected) {
                opened.delete(tip);
            } else if (!(event.target instanceof Node) || !tip.contains(event.target)) {
                setOpen(tip, false);
            }
        }
    });

    // Escape closes every tooltip that a click opened and keeps an enclosing dialog open for that press.
    // (A tooltip pinned open with Visible="true" is not touched.)
    document.addEventListener('keydown', (event) => {
        if (event.key !== 'Escape' || opened.size === 0)
            return;

        // Only a press made inside an open tip (focus on its control or the wrapper) is the tip's: an Escape meant for a menu or
        // dialog elsewhere is left to that popup.
        const target = event.target instanceof Node ? event.target : null;
        let closed = false;
        for (const tip of Array.from(opened)) {
            if (!tip.isConnected) {
                opened.delete(tip);
                continue;
            }

            if (!target || !tip.contains(target))
                continue;

            if (tip.hasAttribute(open))
                closed = true;

            setOpen(tip, false);
            opened.delete(tip);
        }

        if (closed)
            event.preventDefault();
    });
})();

// Step validation (QuasarStepper). Moves focus to the first invalid control inside an element. QuasarStepper calls it, with the id of the step panel, after
// a step failed validation. It waits two animation frames so the fields have drawn aria-invalid first: the fields
// set it in the render that follows the validation, and that render may not have reached the page yet.
window.quasarUi.focusFirstInvalid = (id) => {
    requestAnimationFrame(() => requestAnimationFrame(() => {
        const root = document.getElementById(id);
        const target = root && root.querySelector('[aria-invalid="true"]');
        if (!(target instanceof HTMLElement))
            return;

        // The invalid element can be a group, which cannot take focus itself: use its chosen control, or its first.
        const inner = target.matches('input, button, select, textarea, a[href], [tabindex]') ? target
            : target.querySelector('input:checked:not(:disabled)')
                || target.querySelector('input:not(:disabled), button:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])');
        (inner instanceof HTMLElement ? inner : target).focus();
    }));
};

// QuasarListbox<T>: stop the page from scrolling for the keys the list box uses, and keep the active option in view.
(function installListbox() {
    window.quasarUi = window.quasarUi || {};

    const listKeys = new Set(['ArrowUp', 'ArrowDown', 'Home', 'End', 'PageUp', 'PageDown', ' ']);

    document.addEventListener('keydown', (event) => {
        const target = event.target;
        if (!(target instanceof Element) || !target.matches('[data-quasar-listbox]') || event.altKey)
            return;

        // Ctrl+A selects every item of a multiple list instead of selecting the page.
        if (event.ctrlKey || event.metaKey) {
            if (typeof event.key === 'string' && event.key.toLowerCase() === 'a' && target.getAttribute('aria-multiselectable') === 'true')
                event.preventDefault();

            return;
        }

        if (listKeys.has(event.key))
            event.preventDefault();
    });

    window.quasarUi.listbox = {
        // Scrolls the active option into view. A windowed list may not have drawn it yet, so the distance from the start
        // of the list is given too (top and bottom, -1 when the list is not windowed).
        reveal(listId, optionId, top, bottom) {
            const list = document.getElementById(listId);
            if (!list)
                return;

            const option = optionId ? document.getElementById(optionId) : null;
            if (option) {
                if (typeof option.scrollIntoView === 'function')
                    option.scrollIntoView({ block: 'nearest' });

                return;
            }

            if (typeof top !== 'number' || top < 0)
                return;

            if (top < list.scrollTop)
                list.scrollTop = top;
            else if (bottom > list.scrollTop + list.clientHeight)
                list.scrollTop = Math.max(0, bottom - list.clientHeight);
        },
    };
})();

/* Grid size reports for QuasarGrid.OnSizeChanged. The grid's own box (a ResizeObserver) or the window (resize and
   orientation change) is measured; the width is turned into a band with the thresholds .NET sends (the same numbers as
   the grid's CSS breakpoints), and .NET is called only when the band changes, at most once per animation frame. */
(() => {
    if (window.__quasarSizeObserveInstalled) {
        return;
    }

    window.__quasarSizeObserveInstalled = true;
    window.quasarUi = window.quasarUi || {};
    const watchers = new WeakMap();

    const bandOf = (width, thresholds) => {
        let band = 0;
        for (let index = 1; index < thresholds.length; index++) {
            if (width >= thresholds[index]) {
                band = index;
            }
        }

        return band;
    };

    const stop = (element) => {
        const watcher = element ? watchers.get(element) : null;
        if (!watcher) {
            return;
        }

        watchers.delete(element);
        if (watcher.frame) {
            cancelAnimationFrame(watcher.frame);
        }

        if (watcher.observer) {
            watcher.observer.disconnect();
        }

        if (watcher.followWindow) {
            window.removeEventListener('resize', watcher.schedule);
            window.removeEventListener('orientationchange', watcher.schedule);
        }
    };

    window.quasarUi.sizeObserve = (element, reference, followWindow, thresholds, reportInitial) => {
        if (!element || !reference || !Array.isArray(thresholds) || thresholds.length === 0) {
            return false;
        }

        stop(element);
        const watcher = { band: -1, frame: 0, observer: null, followWindow: !!followWindow, schedule: null, box: null };

        // Measured the way the stylesheet's breakpoints measure, so the reported band is the band the layout uses:
        // the window's media-query width (window.innerWidth, scrollbar included), or the grid's content box, which is what
        // a container query sees (padding and border excluded, transforms ignored).
        const measure = () => {
            if (watcher.followWindow) {
                return { width: window.innerWidth, height: window.innerHeight };
            }

            if (watcher.box) {
                return watcher.box;
            }

            // Before the observer's first report: the computed content box, a fractional number like the observer's, so
            // the first report is not followed at once by a second one for a width a fraction of a pixel away.
            const style = getComputedStyle(element);
            let width = parseFloat(style.width);
            let height = parseFloat(style.height);
            if (!Number.isFinite(width)) width = 0;
            if (!Number.isFinite(height)) height = 0;
            if (style.boxSizing === 'border-box') {
                width -= (parseFloat(style.paddingLeft) || 0) + (parseFloat(style.paddingRight) || 0)
                    + (parseFloat(style.borderLeftWidth) || 0) + (parseFloat(style.borderRightWidth) || 0);
                height -= (parseFloat(style.paddingTop) || 0) + (parseFloat(style.paddingBottom) || 0)
                    + (parseFloat(style.borderTopWidth) || 0) + (parseFloat(style.borderBottomWidth) || 0);
            }

            return { width: Math.max(0, width), height: Math.max(0, height) };
        };

        const check = () => {
            watcher.frame = 0;
            if (!element.isConnected) {
                stop(element);
                return;
            }

            const size = measure();
            const band = bandOf(size.width, thresholds);
            if (band === watcher.band) {
                return;
            }

            const previous = watcher.band;
            watcher.band = band;
            if (previous < 0 && !reportInitial) {
                return;
            }

            reference.invokeMethodAsync('OnSizeChanged', band, previous, size.width, size.height)
                .catch(() => { /* the component is gone */ });
        };

        watcher.schedule = () => {
            if (!watcher.frame) {
                watcher.frame = requestAnimationFrame(check);
            }
        };

        if (watcher.followWindow) {
            window.addEventListener('resize', watcher.schedule);
            window.addEventListener('orientationchange', watcher.schedule);
        } else if (typeof ResizeObserver === 'function') {
            watcher.observer = new ResizeObserver((entries) => {
                const entry = entries[entries.length - 1];
                const sizes = entry ? entry.contentBoxSize : null;
                const content = sizes ? (sizes[0] || sizes) : null;
                if (content) {
                    watcher.box = { width: content.inlineSize, height: content.blockSize };
                } else if (entry && entry.contentRect) {
                    watcher.box = { width: entry.contentRect.width, height: entry.contentRect.height };
                }

                watcher.schedule();
            });
            watcher.observer.observe(element);
        }

        watchers.set(element, watcher);
        check();
        return true;
    };

    window.quasarUi.sizeStop = (element) => stop(element);
})();

// Menu fit (QuasarMenu): when a menu opens, its height is kept within the free space above or below its trigger,
// whichever is larger, through --quasar-menu-fit-height (the stylesheet's cap still applies on top). Nothing is moved:
// the browser still places the menu, and flips it when the other side has more room. The space is measured against the
// layout viewport (documentElement.clientHeight), so a pinch zoom, which only magnifies the page, changes nothing.
// Submenus keep their own cap; a menu without a trigger (a context menu at the pointer) is left alone. Where the
// stylesheet centres menus in the window (a narrow window, or a browser without anchor positioning) the space beside the
// trigger does not limit a menu, so no fit is set; it comes back when the window is wide again while the menu is open.
(function installMenuFit() {
    const gap = 8;
    const smallest = 48;
    const property = '--quasar-menu-fit-height';
    // The width at or below which the stylesheet centres a menu in the window instead of anchoring it to its trigger.
    const narrow = window.matchMedia('(max-width: 600px)');
    const anchored = typeof CSS !== 'undefined' && typeof CSS.supports === 'function' && CSS.supports('position-area: top');
    const centred = () => !anchored || narrow.matches;

    // Open menus that are watched: held weakly, so a menu that Blazor removes while it is open is not kept alive, and
    // dropped from the set on the next look. Each one's state (its trigger and the value last set) is in a WeakMap.
    const open = new Set();
    const states = new WeakMap();
    let frame = 0;

    const triggerOf = (menu, state) => {
        if (state.trigger && state.trigger.isConnected)
            return state.trigger;

        // The trigger is outside the menu: a context menu's own items name the menu in popovertarget (to close it), and a menu
        // is never fitted against its own item.
        const id = menu.id;
        let trigger = null;
        if (id) {
            for (const candidate of document.querySelectorAll(`[popovertarget="${CSS.escape(id)}"]`)) {
                if (candidate instanceof HTMLElement && !menu.contains(candidate)) {
                    trigger = candidate;
                    break;
                }
            }
        }

        state.trigger = trigger;
        return state.trigger;
    };

    const fit = (menu, state) => {
        const trigger = triggerOf(menu, state);
        if (!trigger || centred()) {
            state.value = null;
            menu.style.removeProperty(property);
            return;
        }

        const box = trigger.getBoundingClientRect();
        const height = document.documentElement.clientHeight;

        // The cap is on the menu's height; its margin, and its padding and border when the box is content-sized, come on top.
        // They are taken off, so the capped menu really fits on the larger side and the browser can flip it there.
        const style = getComputedStyle(menu);
        const px = (text) => parseFloat(text) || 0;
        const margins = px(style.marginTop) + px(style.marginBottom);
        const chrome = style.boxSizing === 'border-box'
            ? 0
            : px(style.paddingTop) + px(style.paddingBottom) + px(style.borderTopWidth) + px(style.borderBottomWidth);
        const space = Math.max(box.top, height - box.bottom) - margins - chrome - gap;
        const value = `${Math.max(smallest, Math.floor(space))}px`;
        state.value = value;
        if (menu.style.getPropertyValue(property) !== value)
            menu.style.setProperty(property, value);
    };

    let listening = false;

    // The watched menus that still exist and are open; the others are dropped.
    const each = (action) => {
        for (const ref of Array.from(open)) {
            const menu = ref.deref();
            if (!menu || !menu.isConnected || !window.quasarUi.isPopoverOpen(menu)) {
                open.delete(ref);
                continue;
            }

            action(menu, states.get(menu));
        }

        if (open.size === 0)
            listen(false);
    };

    const refit = () => {
        frame = 0;
        each((menu, state) => fit(menu, state));
    };

    const schedule = () => {
        if (!frame)
            frame = requestAnimationFrame(refit);
    };

    // A scroll inside an open menu does not move its trigger, so it is not a reason to measure again.
    const onScroll = (event) => {
        const target = event.target;
        if (target instanceof Node) {
            for (const ref of open) {
                const menu = ref.deref();
                if (menu && menu.contains(target))
                    return;
            }
        }

        schedule();
    };

    function listen(on) {
        if (on === listening)
            return;

        listening = on;
        const method = on ? 'addEventListener' : 'removeEventListener';
        window[method]('resize', schedule);
        window[method]('scroll', onScroll, true);
        if (typeof narrow.addEventListener === 'function')
            narrow[method]('change', schedule);
    }

    // Blazor writes the whole style attribute when a menu's own style changes (a new MaxHeight or placement while it is
    // open), which drops the fit; it is put back.
    const restyled = new MutationObserver((mutations) => {
        for (const mutation of mutations) {
            const menu = mutation.target;
            const state = states.get(menu);
            if (state && state.value && menu.style.getPropertyValue(property) !== state.value)
                menu.style.setProperty(property, state.value);
        }
    });

    // Measured just before the menu shows, so it is placed with its final height; measured again on every open.
    document.addEventListener('beforetoggle', (event) => {
        const menu = event.target;
        if (!(menu instanceof HTMLElement) || !menu.hasAttribute('data-quasar-menu') || menu.classList.contains('quasar-submenu'))
            return;

        if (event.newState === 'open') {
            let state = states.get(menu);
            if (!state) {
                state = { trigger: null, value: null, ref: new WeakRef(menu) };
                states.set(menu, state);
                restyled.observe(menu, { attributes: true, attributeFilter: ['style'] });
            }

            fit(menu, state);
            if (state.trigger) {
                open.add(state.ref);
                listen(true);
            }
        } else {
            const state = states.get(menu);
            if (state)
                open.delete(state.ref);

            each(() => { });
        }
    }, true);
})();

// Avatar picture fallback (QuasarAvatar): a picture that cannot be loaded marks its avatar with data-quasar-image-failed, and
// the stylesheet then shows the initials that the avatar draws beside the picture. A picture that loads (a new address after
// a failed one) takes the mark off again. Load and error events do not bubble, so both are heard in the capture phase.
(function installAvatarFallback() {
    const avatarOf = (event) => {
        const image = event.target;
        if (!(image instanceof HTMLImageElement))
            return null;

        const avatar = image.parentElement;
        return avatar instanceof HTMLElement && avatar.classList.contains('quasar-avatar') ? avatar : null;
    };

    document.addEventListener('error', (event) => {
        avatarOf(event)?.setAttribute('data-quasar-image-failed', '');
    }, true);

    document.addEventListener('load', (event) => {
        avatarOf(event)?.removeAttribute('data-quasar-image-failed');
    }, true);
})();
