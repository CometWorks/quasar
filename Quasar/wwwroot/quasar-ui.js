// Native dialog helpers for the Quasar dashboard.
//
// This is a classic browser script with no framework and no build step. Blazor
// owns the render tree and the component state. This file only:
//   1. opens and closes the native <dialog> element,
//   2. applies modal or modeless behavior,
//   3. adds optional pointer/keyboard dragging for modeless dialogs,
//   4. adds optional pointer/keyboard resizing from the bottom-right corner,
//   5. reports the native close event back to the Blazor host.
//
// Public surface:
//   quasarUi.dialogs.show(element, options, dotNetRef)
//   quasarUi.dialogs.close(element)
//   quasarUi.dialogs.dispose(element)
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
        dialog.removeEventListener("keydown", state.keydown);
        dialog.removeEventListener("pointerdown", state.pointerdown);
        dialog.removeEventListener("pointerup", state.pointerup);
        state.dragCleanup?.();
        state.dragCleanup = null;
        state.resizeCleanup?.();
        state.resizeCleanup = null;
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

        state.close = () => {
            notifyClosed(state, state.closing ? "close" : "dismissed");
        };

        // Modal dialogs close through the native "cancel" event. This keydown
        // listener exists for the locked case: when Escape is disabled, the
        // dialog itself must swallow it so page-level shortcuts cannot act on
        // the key while the modal owns the screen.
        state.keydown = event => {
            if (event.key !== "Escape")
                return;
            if (options.closeOnEscapeKey === false) {
                event.preventDefault();
                event.stopPropagation();
                return;
            }
            if (modal)
                return;
            state.closing = true;
            dialog.close();
        };

        // A click only counts as a backdrop click when both the press and the
        // release happen outside the dialog. This prevents dragging a text
        // selection out of the dialog from dismissing it.
        state.pointerdown = event => {
            state.pointerDownOutside = isOutside(dialog, event.clientX, event.clientY);
        };

        state.pointerup = event => {
            if (!state.pointerDownOutside || options.backdropClick === false)
                return;
            if (isOutside(dialog, event.clientX, event.clientY)) {
                state.closing = true;
                dialog.close();
            }
        };

        dialog.addEventListener("cancel", state.cancel);
        dialog.addEventListener("close", state.close);
        dialog.addEventListener("keydown", state.keydown);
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

    // Copies text to the clipboard. Returns false when the browser refuses. Used by
    // QuasarCopyablePath. The textarea fallback covers non-secure contexts such as
    // plain HTTP on a LAN address.
    window.quasarUi.copyText = async (text) => {
        try {
            if (navigator.clipboard && window.isSecureContext) {
                await navigator.clipboard.writeText(text);
                return true;
            }
        } catch (error) { /* fall through to the fallback */ }

        let area = null;
        try {
            area = document.createElement('textarea');
            area.value = text;
            area.setAttribute('readonly', '');
            area.style.position = 'fixed';
            area.style.opacity = '0';
            document.body.appendChild(area);
            area.focus();
            area.select();
            return document.execCommand('copy');
        } catch (error) {
            return false;
        } finally {
            if (area && area.parentNode)
                area.parentNode.removeChild(area);
        }
    };

    // Focuses a control by id. A group (radio buttons, chips, toggles, stars) is not
    // focusable itself, so focus goes to its chosen control, or its first. A text
    // field gets the caret at the end. Used by QuasarForm's summary and the clear
    // button of an input field.
    window.quasarUi.focus = (id) => {
        let element = document.getElementById(id);
        if (!element)
            return;

        if (!element.matches('input, button, select, textarea, a[href], [tabindex]')) {
            const inner = element.querySelector('input:checked:not(:disabled)')
                || element.querySelector('input:not(:disabled), button:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])');
            if (inner instanceof HTMLElement)
                element = inner;
        }

        element.focus();
        if (element instanceof HTMLInputElement && element.type === 'text') {
            const end = element.value.length;
            element.setSelectionRange(end, end);
        }
    };

    // Puts the drawn text back into a field that was just locked, when the browser
    // still holds text the user typed and did not commit. The element stays, so
    // focus and selection are kept; a field holding nothing typed is not touched.
    window.quasarUi.resetInputValue = (id, value) => {
        const element = document.getElementById(id);
        if (!(element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement))
            return;

        const text = typeof value === 'string' ? value : '';
        if (element.value !== text)
            element.value = text;
    };

    // Sets the mixed state of a checkbox. A native checkbox only shows it through
    // this script property. Used by the indeterminate checkbox.
    window.quasarUi.setIndeterminate = (id, indeterminate) => {
        const box = document.getElementById(id);
        if (box instanceof HTMLInputElement)
            box.indeterminate = !!indeterminate;
    };

    // Keyboard and focus behaviour for the native controls in Quasar.Ui.Abstractions.
    // Everything is delegated from the document, so the components need no interop
    // and keep working when they render later or inside a native dialog. Without
    // this script the controls still work; they only lose these refinements.
    (function installControlBehaviour() {
        const tabKeys = new Set(['ArrowLeft', 'ArrowRight', 'Home', 'End']);
        const menuKeys = new Set(['ArrowDown', 'ArrowUp', 'Home', 'End']);
        // A whole-number field cannot hold these. A native number input accepts them
        // as typed text and only drops the value later.
        const integerBlockedKeys = new Set(['.', ',', 'e', 'E', '+']);

        const menuItems = (menu) =>
            Array.from(menu.querySelectorAll('[role="menuitem"]:not(:disabled)'));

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

            // Tabs: Blazor moves the selection and focus. This only stops the
            // browser from also scrolling the page for the same keys.
            if (tabKeys.has(event.key) && target.closest('.quasar-tablist')) {
                event.preventDefault();
                return;
            }

            const menu = target.closest('[data-quasar-menu]');
            if (menu && menuKeys.has(event.key)) {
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
                    next = (current - 1 + items.length) % items.length;
                items[next].focus();
                return;
            }

            // Escape dismisses a shown tooltip until the pointer or focus leaves.
            if (event.key === 'Escape') {
                document
                    .querySelectorAll('.quasar-tip:hover, .quasar-tip:focus-within')
                    .forEach((tooltip) => tooltip.classList.add('is-dismissed'));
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
            const menu = target.closest('[data-quasar-menu]');
            const next = event.relatedTarget;
            if (menu && menu.matches(':popover-open') && next instanceof Node && !menu.contains(next))
                menu.hidePopover();
        });

        // The toggle event does not bubble, so listen while it is captured.
        document.addEventListener('toggle', (event) => {
            const menu = event.target;
            if (!(menu instanceof HTMLElement) || !menu.hasAttribute('data-quasar-menu'))
                return;

            const open = event.newState === 'open';
            const trigger = document.querySelector(`[aria-controls="${CSS.escape(menu.id)}"]`);
            if (trigger)
                trigger.setAttribute('aria-expanded', open ? 'true' : 'false');

            if (open) {
                const first = menuItems(menu)[0];
                if (first)
                    first.focus();
            }
        }, true);
    })();

    window.quasarUi.dialogs = {
        /**
         * Opens an already-rendered <dialog>. No-op when the element is gone or
         * already open, which keeps repeated Blazor renders harmless.
         *
         * If opening fails, listeners and scroll locks are rolled back before
         * the error is rethrown, so the host can finish the dialog entry.
         */
        show(element, options, dotNetRef) {
            if (!element || !element.isConnected || element.open)
                return;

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

// Native drag and drop: Firefox only starts a drag when it carries data. Rows marked
// with data-quasar-drag handle the drop in Blazor, so an empty payload is enough.
document.addEventListener("dragstart", event => {
    if (event.target instanceof Element && event.target.closest("[data-quasar-drag]"))
        event.dataTransfer?.setData("text/plain", "");
});

// A1 page parity: click, touch and Escape behaviour for the native tooltip.
(function installTooltipClickToggle() {
    const open = 'data-quasar-tip-open';
    const tipSelector = '.quasar-tip[data-quasar-tip-click]';
    const anyTip = '.quasar-tip';
    // Only elements that can really take focus: a disabled control, a hidden input, or anything hidden, inert or inside
    // the tooltip text cannot, so it never takes the tab stop from the wrapper.
    const focusable = 'a[href], button:not(:disabled), input:not([type="hidden"]):not(:disabled), select:not(:disabled), '
        + 'textarea:not(:disabled), summary, [tabindex]:not([tabindex="-1"]), [contenteditable="true"]';
    const stripped = 'data-quasar-tip-stripped';
    // Set on a wrapper whose aria-label the script wrote from the tooltip text, so it can take it back without
    // touching a caller's own label.
    const named = 'data-quasar-tip-named';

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

    const tipTextOf = (tip) => tip.querySelector(':scope > .quasar-tip-text');

    // The name a control already carries, from its aria-label, its labelledby targets, or its content.
    const nameOf = (control) => {
        const label = (control.getAttribute('aria-label') || '').trim();
        if (label)
            return label;

        const ids = (control.getAttribute('aria-labelledby') || '').split(/\s+/).filter((part) => part);
        if (ids.length > 0) {
            const text = ids.map((id) => (document.getElementById(id)?.textContent || '').trim())
                .filter((part) => part)
                .join(' ');
            if (text)
                return text;
        }

        return (control.textContent || '').trim();
    };

    // True when the wrapper has a name of its own, not counting the tooltip text or the label this script wrote.
    const hasOwnName = (tip, text) => {
        if (!tip.hasAttribute(named) && (tip.getAttribute('aria-label') || '').trim())
            return true;

        const ids = (tip.getAttribute('aria-labelledby') || '').split(/\s+/).filter((part) => part);
        for (const id of ids) {
            const reference = document.getElementById(id);
            if (reference && reference !== text && (reference.textContent || '').trim())
                return true;
        }

        for (const child of tip.children) {
            if (child === text || child.getAttribute('aria-hidden') === 'true')
                continue;
            if ((child.textContent || '').trim())
                return true;
            if (child.querySelector('img[alt]:not([alt=""])'))
                return true;
        }

        return false;
    };

    // An icon-only click wrapper has no name: the icon is aria-hidden and the tip text is aria-hidden too. Use the tip
    // text as the name instead, and drop the description so the same words are not read twice.
    const nameTheButton = (tip) => {
        const text = tipTextOf(tip);
        const label = text ? (text.textContent || '').trim() : '';
        if (!label || hasOwnName(tip, text)) {
            clearName(tip);
            if (text && text.id)
                setAttr(tip, 'aria-describedby', text.id);
            return;
        }

        setAttr(tip, 'aria-label', label);
        setAttr(tip, named, '');
        removeAttr(tip, 'aria-describedby');
    };

    const clearName = (tip) => {
        if (!tip.hasAttribute(named))
            return;

        removeAttr(tip, 'aria-label');
        removeAttr(tip, named);
    };

    const describe = (tip, control) => {
        const before = described.get(tip);
        const text = tipTextOf(tip);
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

        // A tooltip that only repeats the control's name adds nothing as a description; leave it as the visual tip.
        const label = (text.textContent || '').trim();
        const name = nameOf(control);
        if (label && name && label.localeCompare(name, undefined, { sensitivity: 'accent' }) === 0)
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
        if (carrier === tip)
            nameTheButton(tip);
        else
            clearName(tip);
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
        clearName(tip);
        const text = tipTextOf(tip);
        if (text && text.id)
            setAttr(tip, 'aria-describedby', text.id);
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
        else {
            clearName(tip);
            describe(tip, tipTextOf(tip) ? firstFocusable(tip) : null);
        }
    };

    // The tips an added node is, holds or sits inside.
    const collect = (node, found) => {
        if (node.matches(anyTip))
            found.add(node);

        // A node with no element children holds no tip below it.
        if (node.firstElementChild !== null)
            for (const tip of node.querySelectorAll(anyTip))
                found.add(tip);

        const host = node.parentElement ? node.parentElement.closest(anyTip) : null;
        if (host)
            found.add(host);
    };

    // A click tip removed from the document gives up its place in the click state, so a detached subtree is not kept.
    const pruneOpened = () => {
        for (const tip of Array.from(opened)) {
            if (!tip.isConnected)
                opened.delete(tip);
        }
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

                    // A removed child (the focusable control, or its replacement) means the host tip must look again:
                    // the wrapper may have to become the button, or stop being it.
                    const host = mutation.target instanceof Element ? mutation.target.closest(anyTip) : null;
                    if (host)
                        found.add(host);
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

            pruneOpened();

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
        // dialog elsewhere is left to that popup. A press on the page itself (focus on the body, which is where a mouse click
        // on a button leaves it in some browsers) dismisses the tips a click opened.
        const target = event.target instanceof Node ? event.target : null;
        const onPage = target === document.body || target === document.documentElement;
        let closed = false;
        for (const tip of Array.from(opened)) {
            if (!tip.isConnected) {
                opened.delete(tip);
                continue;
            }

            if (!onPage && (!target || !tip.contains(target)))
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
