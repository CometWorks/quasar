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

    // A second copy of the script would add every document listener again. The marker is an own symbol on window, so
    // neither a polluted Object.prototype nor an inherited quasarUi object can make the first copy believe it already
    // ran; the whole file installs once.
    const installedKey = Symbol.for("quasar.ui.installed");
    if (Object.prototype.hasOwnProperty.call(window, installedKey)) return;
    Object.defineProperty(window, installedKey, { value: true, configurable: true });

    if (!Object.prototype.hasOwnProperty.call(window, "quasarUi")
        || !window.quasarUi || typeof window.quasarUi !== "object")
        window.quasarUi = {};

    // The element that opened a context menu, so closing the menu can return focus there. A context menu has no trigger
    // button of its own (its trigger is the right-click), so the generic aria-controls lookup cannot find one. It is local
    // to this script, shared by the control and popup blocks, so no page global can replace it.
    const contextReturnFocus = new WeakMap();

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

    // The control that owns a menu or popover: the real trigger names the panel in popovertarget. A page element may
    // also mention the panel in aria-controls; it is only a fallback when no real trigger exists, so a decoy cannot
    // shadow the trigger for the disabled guard or the focus return. A panel without an id has no owner: an empty id
    // would build [aria-controls=""], which matches any element with an empty aria-controls.
    window.quasarUi.popoverOwner = (panel) => {
        if (!panel || !panel.id)
            return null;

        const id = CSS.escape(panel.id);

        // A menu's own items and a ClosePopover control also carry popovertarget for the panel, but they only hide it.
        // The real opener is an outside candidate without popovertargetaction="hide"; the component's trigger carries
        // data-quasar-popover-trigger, which a bare page decoy does not. An enabled real trigger wins, then another
        // enabled opener; among disabled candidates the marked component trigger wins, then one with aria-controls, then
        // any other, so the disabled guard can decide on the component's state.
        let enabledOther = null;
        let disabledReal = null;
        let disabledWithControls = null;
        let disabledOnly = null;
        for (const candidate of document.querySelectorAll(`[popovertarget="${id}"]`)) {
            if (panel.contains(candidate)
                || candidate.getAttribute('popovertargetaction')?.toLowerCase() === 'hide')
                continue;

            const disabled = candidate.matches(':disabled, [aria-disabled="true"]');
            if (!disabled) {
                if (candidate.hasAttribute('data-quasar-popover-trigger'))
                    return candidate;

                enabledOther ??= candidate;
                continue;
            }

            if (candidate.hasAttribute('data-quasar-popover-trigger'))
                disabledReal ??= candidate;
            else if (candidate.getAttribute('aria-controls') === panel.id)
                disabledWithControls ??= candidate;
            else
                disabledOnly ??= candidate;
        }

        if (enabledOther)
            return enabledOther;
        if (disabledReal)
            return disabledReal;

        // A context menu's region is an aria-controls owner without popovertarget; it is checked before a bare disabled
        // popovertarget decoy so the region (and the context-focus map) wins. Hide and disabled controls are skipped.
        for (const candidate of document.querySelectorAll(`[aria-controls="${id}"]`)) {
            if (panel.contains(candidate)
                || candidate.getAttribute('popovertargetaction')?.toLowerCase() === 'hide'
                || candidate.matches(':disabled, [aria-disabled="true"]'))
                continue;

            return candidate;
        }

        if (disabledWithControls)
            return disabledWithControls;
        if (disabledOnly)
            return disabledOnly;

        return null;
    };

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
        const tabKeys = new Set(['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End']);
        const menuKeys = new Set(['ArrowDown', 'ArrowUp', 'Home', 'End']);
        // A whole-number field cannot hold these. A native number input accepts them
        // as typed text and only drops the value later.
        const integerBlockedKeys = new Set(['.', ',', 'e', 'E', '+']);
        const popoverOpen = window.quasarUi.isPopoverOpen;
        // The real trigger of a panel names it in popovertarget. aria-controls alone can belong to a context menu's
        // region or to a page control that merely describes the panel; it is not a trigger and must not be one.
        const triggerOf = (panel) => {
            const owner = window.quasarUi.popoverOwner(panel);
            return owner && owner.getAttribute('popovertarget') === panel.id
                && owner.getAttribute('popovertargetaction')?.toLowerCase() !== 'hide' ? owner : null;
        };
        // A pointer press on a trigger is a click in progress. Focus moving to the trigger then is not the user tabbing
        // away, so the focusout close leaves the click to toggle the panel.
        let triggerPressed = false;
        document.addEventListener('pointerdown', (event) => {
            triggerPressed = event.target instanceof Element && event.target.closest('[popovertarget]') !== null;
        }, true);
        const releaseTrigger = () => { triggerPressed = false; };
        document.addEventListener('pointerup', releaseTrigger, true);
        document.addEventListener('pointercancel', releaseTrigger, true);
        document.addEventListener('keydown', releaseTrigger, true);
        window.addEventListener('blur', releaseTrigger);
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

            // Escape dismisses a shown tooltip until the pointer or focus leaves.
            if (event.key === 'Escape') {
                document
                    .querySelectorAll('.quasar-tip:hover, .quasar-tip:focus-within')
                    .forEach((tooltip) => tooltip.classList.add('is-dismissed'));
            }
        });

        // No key typed in the tab bar is kept from other listeners here: a handler of the page on an element around the tabs, a
        // shortcut script and the dialog's Escape all see every key as they would anywhere else. The tab bar's own key handler
        // (in QuasarTabs) is what skips a key the bar does not act on, without drawing the tabs again.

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
                // here would let the same click open it again. A keyboard Tab to the
                // same trigger is not a click and still closes the panel.
                const invoker = next instanceof Element ? next.closest('[popovertarget]') : null;
                if (invoker && invoker.getAttribute('popovertarget') === menu.id && triggerPressed)
                    return;

                menu.hidePopover();
            }
        });


        // The toggle event does not bubble, so listen while it is captured.
        document.addEventListener('toggle', (event) => {
            const menu = event.target;
            if (!(menu instanceof HTMLElement))
                return;

            // (A QuasarDisclosure's own toggle is handled in installDisclosureToggle.)
            const isMenu = menu.hasAttribute('data-quasar-menu');
            if (!isMenu && !menu.hasAttribute('data-quasar-popover'))
                return;

            const open = event.newState === 'open';
            const hadFocus = menu.dataset.quasarHadFocus === '1';
            if (!open) {
                delete menu.dataset.quasarHoverOpen;
                delete menu.dataset.quasarHadFocus;
            }
            // A real trigger names the panel in popovertarget. An aria-controls alone can also belong to a context
            // menu's region, which is not a trigger and cannot take focus; it must not take the focus-return path.
            const trigger = triggerOf(menu);
            if (trigger)
                trigger.setAttribute('aria-expanded', open ? 'true' : 'false');

            if (open) {
                // A menu focuses its first item; a popover its first control.
                const first = isMenu
                    ? menuItems(menu)[0]
                    : menu.querySelector('input:not(:disabled), button:not(:disabled), select:not(:disabled), textarea:not(:disabled), [href], [tabindex]:not([tabindex="-1"])');
                if (first && !menu.dataset.quasarHoverOpen)
                    first.focus();
            } else if (!popoverOpen(menu)) {
                // The map holds the opener only while the menu is really closed. A close queued by hiding a menu that
                // is shown again at a new place (a second right click) must not drop it.
                const returnFocus = contextReturnFocus.get(menu);
                contextReturnFocus.delete(menu);
                if (trigger && (hadFocus || menu.contains(document.activeElement))) {
                    // Light dismiss and Escape return focus to the trigger of a menu or a popover. A trigger disabled
                    // while the panel was open cannot take focus; try its nearest usable ancestor, otherwise let the
                    // browser place focus.
                    if (trigger.matches(':disabled, [aria-disabled="true"]')) {
                        const fallback = trigger.parentElement?.closest(
                            '[tabindex]:not(:disabled):not([aria-disabled="true"]):not([inert]), '
                            + 'a[href]:not([aria-disabled="true"]):not([inert]), '
                            + 'button:not(:disabled):not([aria-disabled="true"]), '
                            + 'input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [contenteditable="true"]');
                        fallback?.focus();
                    } else {
                        trigger.focus();
                    }
                } else if (!trigger && (hadFocus || menu.contains(document.activeElement))) {
                    // A context menu has no trigger button: return focus to the element that was focused when it opened.
                    if (returnFocus && returnFocus.isConnected)
                        returnFocus.focus();
                }
            }
        }, true);

        // A popover or menu whose trigger is disabled stays closed, whoever asks: a page script's showPopover(), the
        // component's own Open, a click that got through. The browser refuses only a click on a disabled button; a call to
        // showPopover() ignores the trigger. The event can be cancelled only for an open, and it runs before the other
        // beforetoggle listeners of this file, which then skip the open that was refused.
        document.addEventListener('beforetoggle', (event) => {
            const panel = event.target;
            if (!(panel instanceof HTMLElement)
                || !(panel.hasAttribute('data-quasar-menu') || panel.hasAttribute('data-quasar-popover')))
                return;

            // Firefox can move focus out of a popover before the toggle event, so note whether the panel held focus while
            // it is still open: the close handler uses this to return focus even after the browser moved it.
            if (event.newState === 'closed') {
                if (panel.contains(document.activeElement))
                    panel.dataset.quasarHadFocus = '1';
                return;
            }

            if (event.newState !== 'open')
                return;

            delete panel.dataset.quasarHadFocus;
            const trigger = triggerOf(panel);
            if (trigger && trigger.matches(':disabled, [aria-disabled="true"]'))
                event.preventDefault();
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
            // A popover that is not connected cannot be shown, and one whose trigger is disabled is refused by the beforetoggle
            // listener in installControlBehaviour: the answer below says so.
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

        // The menu/popover focus return is handled by the first toggle listener (installControlBehaviour), which now
        // covers menus as well as popovers; there is no lazy-only special case here.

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
                if (menu) {
                    // A removed or closed menu must not stay strongly held by its observer (nor its cached trigger).
                    states.get(menu)?.observer?.disconnect();
                    states.delete(menu);
                }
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

    // Measured just before the menu shows, so it is placed with its final height; measured again on every open.
    document.addEventListener('beforetoggle', (event) => {
        const menu = event.target;
        if (event.defaultPrevented || !(menu instanceof HTMLElement) || !menu.hasAttribute('data-quasar-menu') || menu.classList.contains('quasar-submenu'))
            return;

        if (event.newState === 'open') {
            let state = states.get(menu);
            if (!state) {
                state = { trigger: null, value: null, ref: new WeakRef(menu), observer: null };
                states.set(menu, state);
            }

            if (!state.observer) {
                // One observer per open menu: a MutationObserver has disconnect(), not unobserve(), and this keeps a removed
                // menu out of a module-level observer's strong roots. Blazor writes the whole style attribute when a menu's
                // own style changes (a new MaxHeight or placement while it is open), which drops the fit; it is put back.
                state.observer = new MutationObserver(() => {
                    if (state.value && menu.style.getPropertyValue(property) !== state.value)
                        menu.style.setProperty(property, state.value);
                });
                state.observer.observe(menu, { attributes: true, attributeFilter: ['style'] });
            }

            fit(menu, state);
            if (state.trigger) {
                open.add(state.ref);
                listen(true);
            }
        } else {
            const state = states.get(menu);
            if (state) {
                open.delete(state.ref);
                state.observer?.disconnect();
                states.delete(menu);
            }

            each(() => { });
        }
    }, true);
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

        // Only the two arrows need the direction below, so no other key press reads a computed style.
        if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight')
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
                try {
                    menu.hidePopover();
                } catch {
                    // A menu that is not a popover, or one that has left the page, has nothing to close.
                }

                const owner = window.quasarUi.popoverOwner(menu);
                if (owner instanceof HTMLElement && owner.getAttribute('popovertarget') === menu.id)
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
                if (!panel || !panel.dataset.quasarHoverOpen || !popoverOpen(panel))
                    return;

                try {
                    panel.hidePopover();
                } catch {
                    // A menu that is not a popover, or one that has left the page, has nothing to close.
                }
            });
        }

        // A disabled submenu item does not open its submenu by hovering either.
        if (!hasPopovers || !row.matches('[data-quasar-submenu]') || row.matches(':disabled, [aria-disabled="true"]'))
            return;

        const panel = document.getElementById(row.getAttribute('aria-controls') || '');
        if (!panel || popoverOpen(panel))
            return;

        panel.dataset.quasarHoverOpen = '1';
        try {
            panel.showPopover();
        } catch {
            // A menu that is not a popover, or one that has left the page, cannot be opened.
            delete panel.dataset.quasarHoverOpen;
        }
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
    // Drops the menu that is waiting for the button release, if there is one.
    let cancelPendingMenu = null;
    for (const name of ['pointerdown', 'pointerup', 'pointercancel'])
        document.addEventListener(name, (event) => { pointerIsDown = event.type === 'pointerdown'; }, true);
    // A release can be lost (the window lost focus during the press), and a keyboard-origin context menu (the menu key,
    // Shift+F10) would then wait for a release that never comes. A key press or a lost focus means no press is in progress,
    // and a menu still waiting for the release is dropped, so an unrelated later release does not open it.
    document.addEventListener('keydown', () => { pointerIsDown = false; cancelPendingMenu?.(); }, true);
    window.addEventListener('blur', () => { pointerIsDown = false; cancelPendingMenu?.(); });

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
            const wasOpen = popoverOpen(menu);
            // Only a closed menu records its opener; a second open while it is already showing would record a menu item
            // and focus that hidden item on close. A right click does not always focus its target, so the target (or its
            // nearest focusable ancestor) is the opener; the element focused before the click is only the fallback.
            if (!wasOpen) {
                const focusable = target instanceof Element
                    ? target.closest('button:not(:disabled), a[href], [tabindex], summary, audio[controls], video[controls], input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [contenteditable="true"]')
                    : null;
                const opener = focusable instanceof HTMLElement
                    ? focusable
                    : document.activeElement instanceof HTMLElement
                        && document.activeElement !== document.body
                        && !menu.contains(document.activeElement)
                        ? document.activeElement
                        : null;
                contextReturnFocus.set(menu, opener && !menu.contains(opener) ? opener : null);
            }
            try {
                if (wasOpen)
                    menu.hidePopover();
                menu.showPopover();
            } catch {
                // A menu that is not a popover, or one removed before the deferred open ran, cannot be shown.
                return;
            }

            // Keep the menu inside the window.
            const box = menu.getBoundingClientRect();
            place(x + Math.min(0, window.innerWidth - box.right - 4), y + Math.min(0, window.innerHeight - box.bottom - 4));
        };

        cancelPendingMenu?.();
        if (pointerIsDown) {
            const stopWaiting = () => {
                document.removeEventListener('pointerup', afterPress, true);
                document.removeEventListener('pointercancel', afterPress, true);
                cancelPendingMenu = null;
            };
            const afterPress = () => {
                stopWaiting();
                setTimeout(open, 0);
            };
            cancelPendingMenu = stopWaiting;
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

        // Alt, Ctrl and Meta with an arrow are the browser's (history) or the screen reader's, so they are left alone.
        if (event.altKey || event.ctrlKey || event.metaKey)
            return;

        // Only a field, menu or slide inside the control keeps its own keys. One around the control (a tab bar in a
        // popover or a menu) does not: the control's keys are still swapped.
        const host = event.target.closest('[data-quasar-mirror-keys]');
        const inner = event.target.closest(own);
        if (!host || (inner && host.contains(inner)) || getComputedStyle(host).direction !== 'rtl')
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
        event.target.dispatchEvent(copy);
    }, true);
})();

(function installDisclosureToggle() {
        // A click on the summary of a QuasarDisclosure. The component toggles from the quasardisclosuretoggle event, so the
        // browser's own toggle is cancelled and cannot reverse it. A click inside a link, button, field or other native
        // control placed in the summary is that control's own and keeps its default action. A click inside a custom control
        // (an element with a control role or a tabindex) has no default action of its own, so it is cancelled too, to keep the
        // browser from toggling the details; its own handlers still run and it does not toggle the disclosure. A click that
        // ends a drag selection of the summary's text toggles nothing.
        const nativeControls = 'a[href], button, input, select, textarea, label, audio[controls], video[controls], [contenteditable]:not([contenteditable="false"])';
        const customControls = '[role="button"], [role="link"], [role="checkbox"], [role="switch"], [role="menuitem"], [role="tab"]';
        // 'native' when a native control holds the target, 'custom' when only a custom control does, otherwise null.
        const summaryControlKind = (target, summary) => {
            let kind = null;
            for (let node = target; node && node !== summary; node = node.parentElement) {
                if (node.matches(nativeControls))
                    return 'native';
                if (node.matches(customControls) || (node.hasAttribute('tabindex') && node.tabIndex >= 0))
                    kind = 'custom';
            }
            return kind;
        };
        // Whether text of the summary was already selected when the mouse button went down: a click on selected text is a
        // plain click, while a selection that appears during the press was made by dragging.
        let selectedAtPress = false;
        const summarySelected = (summary) => {
            const selection = window.getSelection();
            return !!selection && !selection.isCollapsed && summary.contains(selection.anchorNode) && summary.contains(selection.focusNode);
        };
        document.addEventListener('mousedown', (event) => {
            const summary = event.target instanceof Element ? event.target.closest('summary.quasar-disclosure-summary') : null;
            selectedAtPress = !!summary && summarySelected(summary);
        }, true);
        document.addEventListener('click', (event) => {
            const target = event.target;
            if (!(target instanceof Element))
                return;
            const summary = target.closest('summary.quasar-disclosure-summary');
            if (!summary)
                return;
            const kind = summaryControlKind(target, summary);
            if (kind === 'native')
                return;
            event.preventDefault();
            if (kind === 'custom')
                return;
            const pressed = event.detail > 0 && selectedAtPress;
            selectedAtPress = false;
            // A keyboard or script click (detail 0) is a plain click, even when text in the summary is selected: only a
            // selection left by a mouse press toggles nothing.
            if (event.detail > 0 && !pressed && summarySelected(summary))
                return;
            summary.dispatchEvent(new CustomEvent('quasardisclosuretoggle', { bubbles: true }));
        });

    // The browser can open or close a details element itself (find in page opens the one holding the match).
    document.addEventListener('toggle', (event) => {
        const details = event.target;
        if (!(details instanceof HTMLDetailsElement) || !details.classList.contains('quasar-disclosure'))
            return;
        if (details.open !== (details.getAttribute('data-quasar-open') === 'true'))
            (details.querySelector(':scope > summary') ?? details).dispatchEvent(new CustomEvent(details.open ? 'quasardisclosureopen' : 'quasardisclosureclose', { bubbles: true }));
    }, true);
})();
})();
