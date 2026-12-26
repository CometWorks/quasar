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
//   quasarUi.downloadText(name, text, type), readLocal(key), writeLocal(key, value)
//   quasarUi.windows.attach(id, axis, dotNetRef), windows.detach(id), windows.measure(id, axis, changedOnly)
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

    // The members of an element as the browser defines them. A form field hides the member of its form that has the same name,
    // such as closest, id or parentElement: the script would get the field instead, so a call would fail and a loop that climbs
    // to the parent would never end. Any element that the page can choose, such as the target of an event or a menu, can be a
    // form. This is only for using a member: the element itself is what is compared, stored or passed on.
    const membersOf = (type, object) => new Proxy(type.prototype, {
        get: (members, name) => {
            const value = Reflect.get(members, name, object);
            return typeof value === 'function' ? value.bind(object) : value;
        },
        set: (members, name, value) => Reflect.set(members, name, value, object),
    });
    const native = (element) => element instanceof HTMLFormElement ? membersOf(HTMLFormElement, element) : element;

    // The same for the document: a form, image, frame, embed or object hides the member of the document that has its name,
    // such as getElementById or body.
    const page = membersOf(HTMLDocument, document);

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
            page.documentElement.classList.add("quasar-dialog-open");
    }

    /**
     * Releases one scroll lock. Safe to call only once per matching lock;
     * cleanup() tracks whether the dialog acquired one.
     */
    function unlockScroll() {
        if (scrollLocks > 0 && --scrollLocks === 0)
            page.documentElement.classList.remove("quasar-dialog-open");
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
            native(handle).setPointerCapture(event.pointerId);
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
                native(handle).releasePointerCapture(event.pointerId);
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

        native(handle).addEventListener("pointerdown", pointerdown);
        native(handle).addEventListener("pointermove", pointermove);
        native(handle).addEventListener("pointerup", pointerup);
        native(handle).addEventListener("pointercancel", pointerup);
        native(handle).addEventListener("keydown", keydown);

        return () => {
            native(handle).removeEventListener("pointerdown", pointerdown);
            native(handle).removeEventListener("pointermove", pointermove);
            native(handle).removeEventListener("pointerup", pointerup);
            native(handle).removeEventListener("pointercancel", pointerup);
            native(handle).removeEventListener("keydown", keydown);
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
            native(handle).setPointerCapture(event.pointerId);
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
                native(handle).releasePointerCapture(event.pointerId);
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

        native(handle).addEventListener("pointerdown", pointerdown);
        native(handle).addEventListener("pointermove", pointermove);
        native(handle).addEventListener("pointerup", pointerup);
        native(handle).addEventListener("pointercancel", pointerup);
        native(handle).addEventListener("keydown", keydown);

        return () => {
            native(handle).removeEventListener("pointerdown", pointerdown);
            native(handle).removeEventListener("pointermove", pointermove);
            native(handle).removeEventListener("pointerup", pointerup);
            native(handle).removeEventListener("pointercancel", pointerup);
            native(handle).removeEventListener("keydown", keydown);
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
        const hasText = description && native(description).textContent.trim().length > 0;
        const current = dialog.getAttribute("aria-describedby");

        if (!hasText) {
            if (state.descriptionId && current === state.descriptionId)
                dialog.removeAttribute("aria-describedby");
            state.descriptionId = null;
            return;
        }

        if (!native(description).id || page.getElementById(native(description).id) !== description) {
            let id;
            do {
                id = "quasar-dialog-description-" + (++nextDescriptionId);
            } while (page.getElementById(id));
            native(description).id = id;
        }

        if (!current || (state.descriptionId && current === state.descriptionId)) {
            dialog.setAttribute("aria-describedby", native(description).id);
            state.descriptionId = native(description).id;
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
        // listener below. While focus is inside a row being edited
        // (data-quasar-editing), Escape ends that edit and must not also close
        // the dialog; the second Escape, with the mark gone, closes it.
        const editingInFocus = () => page.activeElement instanceof Element
            && dialog.contains(page.activeElement)
            && native(page.activeElement).closest("[data-quasar-editing]") !== null;

        state.cancel = event => {
            if (editingInFocus()) {
                event.preventDefault();
                return;
            }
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
            if (editingInFocus()) {
                event.preventDefault();
                return;
            }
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
            return element instanceof Element && native(element).matches(':popover-open');
        } catch {
            return false;
        }
    };

    // The control that owns a menu or popover: the real trigger names the panel in popovertarget. A page element may
    // also mention the panel in aria-controls; it is only a fallback when no real trigger exists, so a decoy cannot
    // shadow the trigger for the disabled guard or the focus return. A panel without an id has no owner: an empty id
    // would build [aria-controls=""], which matches any element with an empty aria-controls.
    window.quasarUi.popoverOwner = (panel) => {
        if (!panel || !native(panel).id)
            return null;

        const id = CSS.escape(native(panel).id);

        // A menu's own items and a ClosePopover control also carry popovertarget for the panel, but they only hide it.
        // The real opener is an outside candidate without popovertargetaction="hide"; the component's trigger carries
        // data-quasar-popover-trigger, which a bare page decoy does not. An enabled real trigger wins, then another
        // enabled opener; among disabled candidates the marked component trigger wins, then one with aria-controls, then
        // any other, so the disabled guard can decide on the component's state.
        let enabledOther = null;
        let disabledReal = null;
        let disabledWithControls = null;
        let disabledOnly = null;
        for (const candidate of page.querySelectorAll(`[popovertarget="${id}"]`)) {
            if (native(panel).contains(candidate)
                || native(candidate).getAttribute('popovertargetaction')?.toLowerCase() === 'hide')
                continue;

            const disabled = native(candidate).matches(':disabled, [aria-disabled="true"]');
            if (!disabled) {
                if (native(candidate).hasAttribute('data-quasar-popover-trigger'))
                    return candidate;

                enabledOther ??= candidate;
                continue;
            }

            if (native(candidate).hasAttribute('data-quasar-popover-trigger'))
                disabledReal ??= candidate;
            else if (native(candidate).getAttribute('aria-controls') === native(panel).id)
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
        for (const candidate of page.querySelectorAll(`[aria-controls="${id}"]`)) {
            if (native(panel).contains(candidate)
                || native(candidate).getAttribute('popovertargetaction')?.toLowerCase() === 'hide'
                || native(candidate).matches(':disabled, [aria-disabled="true"]'))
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
        } catch { /* fall through to the fallback */ }

        let area = null;
        try {
            area = page.createElement('textarea');
            area.value = text;
            area.setAttribute('readonly', '');
            area.style.position = 'fixed';
            area.style.opacity = '0';
            page.body.appendChild(area);
            area.focus();
            area.select();
            return page.execCommand('copy');
        } catch {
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
        let element = page.getElementById(id);
        if (!element)
            return;

        if (!native(element).matches('input, button, select, textarea, a[href], [tabindex]')) {
            const inner = native(element).querySelector('input:checked:not(:disabled)')
                || native(element).querySelector('input:not(:disabled), button:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])');
            if (inner instanceof HTMLElement)
                element = inner;
        }

        native(element).focus();
        if (element instanceof HTMLInputElement && element.type === 'text') {
            const end = element.value.length;
            element.setSelectionRange(end, end);
        }
    };

    // Puts the drawn text back into a field that was just locked, when the browser
    // still holds text the user typed and did not commit. The element stays, so
    // focus and selection are kept; a field holding nothing typed is not touched.
    window.quasarUi.resetInputValue = (id, value) => {
        const element = page.getElementById(id);
        if (!(element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement))
            return;

        const text = typeof value === 'string' ? value : '';
        if (element.value !== text)
            element.value = text;
    };

    // Sets the mixed state of a checkbox. A native checkbox only shows it through
    // this script property. Used by the indeterminate checkbox.
    window.quasarUi.setIndeterminate = (id, indeterminate) => {
        const box = page.getElementById(id);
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
            return owner && native(owner).getAttribute('popovertarget') === native(panel).id
                && native(owner).getAttribute('popovertargetaction')?.toLowerCase() !== 'hide' ? owner : null;
        };
        // A pointer press on a trigger is a click in progress. Focus moving to the trigger then is not the user tabbing
        // away, so the focusout close leaves the click to toggle the panel.
        let triggerPressed = false;
        page.addEventListener('pointerdown', (event) => {
            triggerPressed = event.target instanceof Element && native(event.target).closest('[popovertarget]') !== null;
        }, true);
        const releaseTrigger = () => { triggerPressed = false; };
        page.addEventListener('pointerup', releaseTrigger, true);
        page.addEventListener('pointercancel', releaseTrigger, true);
        page.addEventListener('keydown', releaseTrigger, true);
        window.addEventListener('blur', releaseTrigger);
        // Alt, Ctrl and Meta with an arrow, Home or End are the browser's (history, page top and bottom) or the screen
        // reader's: the controls below leave them alone, and so does the script.
        const plainKey = (event) => !event.altKey && !event.ctrlKey && !event.metaKey;

        // Items of this menu only: a submenu keeps its own items.
        const menuItems = (menu) =>
            Array.from(native(menu).querySelectorAll('[role="menuitem"]:not(:disabled)'))
                .filter((item) => native(item).closest('[data-quasar-menu]') === menu);

        page.addEventListener('keydown', (event) => {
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
            const tablist = native(target).closest('.quasar-tablist');
            const upDown = event.key === 'ArrowUp' || event.key === 'ArrowDown';
            if (tabKeys.has(event.key) && tablist && plainKey(event) && (!upDown || native(tablist).getAttribute('aria-orientation') === 'vertical')) {
                event.preventDefault();
                return;
            }

            const menu = native(target).closest('[data-quasar-menu]');
            // A text field, a text area, a select or editable text inside the menu keeps its own keys (caret, line start and end,
            // the options of a select); only the menu's items take the menu's keys.
            const inField = target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement
                || target instanceof HTMLSelectElement || native(target).isContentEditable;
            if (menu && menuKeys.has(event.key) && plainKey(event) && !inField) {
                const items = menuItems(menu);
                if (items.length === 0)
                    return;

                event.preventDefault();
                const current = items.indexOf(page.activeElement);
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
                native(items[next]).focus();
                return;
            }

            // Escape dismisses a shown tooltip until the pointer or focus leaves.
            if (event.key === 'Escape') {
                page
                    .querySelectorAll('.quasar-tip:hover, .quasar-tip:focus-within')
                    .forEach((tooltip) => native(tooltip).classList.add('is-dismissed'));
            }
        });

        // No key typed in the tab bar is kept from other listeners here: a handler of the page on an element around the tabs, a
        // shortcut script and the dialog's Escape all see every key as they would anywhere else. The tab bar's own key handler
        // (in QuasarTabs) is what skips a key the bar does not act on, without drawing the tabs again.

        // Capturing, because pointerleave does not bubble.
        page.addEventListener('pointerleave', (event) => {
            if (event.target instanceof Element && native(event.target).classList.contains('quasar-tip'))
                native(event.target).classList.remove('is-dismissed');
        }, true);

        page.addEventListener('focusout', (event) => {
            const target = event.target;
            if (!(target instanceof Element))
                return;

            const tooltip = native(target).closest('.quasar-tip.is-dismissed');
            if (tooltip && !(event.relatedTarget instanceof Node && native(tooltip).contains(event.relatedTarget)))
                native(tooltip).classList.remove('is-dismissed');

            // A menu closes when focus moves to something outside it. A null
            // target means a click on a non-focusable part of the menu itself.
            // A submenu sits inside its parent menu, so when focus leaves both, every menu in the chain that does not
            // hold the next focus target closes, from the innermost out; it stops at the first one that holds it.
            const next = event.relatedTarget;
            if (!(next instanceof Node))
                return;

            for (let menu = native(target).closest('[data-quasar-menu], [data-quasar-popover]'); menu;
                menu = native(native(menu).parentElement)?.closest('[data-quasar-menu], [data-quasar-popover]')) {
                if (native(menu).contains(next))
                    break;

                if (!popoverOpen(menu))
                    continue;

                // A click on the button that owns the panel must toggle it. Hiding it
                // here would let the same click open it again. A keyboard Tab to the
                // same trigger is not a click and still closes the panel.
                const invoker = next instanceof Element ? native(next).closest('[popovertarget]') : null;
                if (invoker && native(invoker).getAttribute('popovertarget') === native(menu).id && triggerPressed)
                    return;

                native(menu).hidePopover();
            }
        });


        // The toggle event does not bubble, so listen while it is captured.
        page.addEventListener('toggle', (event) => {
            const menu = event.target;
            if (!(menu instanceof HTMLElement))
                return;

            // (A QuasarDisclosure's own toggle is handled in installDisclosureToggle.)
            const isMenu = native(menu).hasAttribute('data-quasar-menu');
            if (!isMenu && !native(menu).hasAttribute('data-quasar-popover'))
                return;

            const open = event.newState === 'open';
            const hadFocus = native(menu).dataset.quasarHadFocus === '1';
            if (!open) {
                delete native(menu).dataset.quasarHoverOpen;
                delete native(menu).dataset.quasarHadFocus;
            }
            // A real trigger names the panel in popovertarget. An aria-controls alone can also belong to a context
            // menu's region, which is not a trigger and cannot take focus; it must not take the focus-return path.
            const trigger = triggerOf(menu);
            if (trigger)
                native(trigger).setAttribute('aria-expanded', open ? 'true' : 'false');

            if (open) {
                // A menu focuses its first item; a popover its first control.
                const first = isMenu
                    ? menuItems(menu)[0]
                    : native(menu).querySelector('input:not(:disabled), button:not(:disabled), select:not(:disabled), textarea:not(:disabled), [href], [tabindex]:not([tabindex="-1"])');
                if (first && !native(menu).dataset.quasarHoverOpen)
                    native(first).focus();
            } else if (!popoverOpen(menu)) {
                // The map holds the opener only while the menu is really closed. A close queued by hiding a menu that
                // is shown again at a new place (a second right click) must not drop it.
                const returnFocus = contextReturnFocus.get(menu);
                contextReturnFocus.delete(menu);
                if (trigger && (hadFocus || native(menu).contains(page.activeElement))) {
                    // Light dismiss and Escape return focus to the trigger of a menu or a popover. A trigger disabled
                    // while the panel was open cannot take focus; try its nearest usable ancestor, otherwise let the
                    // browser place focus.
                    if (native(trigger).matches(':disabled, [aria-disabled="true"]')) {
                        const fallback = native(native(trigger).parentElement)?.closest(
                            '[tabindex]:not(:disabled):not([aria-disabled="true"]):not([inert]), '
                            + 'a[href]:not([aria-disabled="true"]):not([inert]), '
                            + 'button:not(:disabled):not([aria-disabled="true"]), '
                            + 'input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [contenteditable="true"]');
                        native(fallback)?.focus();
                    } else {
                        native(trigger).focus();
                    }
                } else if (!trigger && (hadFocus || native(menu).contains(page.activeElement))) {
                    // A context menu has no trigger button: return focus to the element that was focused when it opened.
                    if (returnFocus && native(returnFocus).isConnected)
                        native(returnFocus).focus();
                }
            }
        }, true);

        // A popover or menu whose trigger is disabled stays closed, whoever asks: a page script's showPopover(), the
        // component's own Open, a click that got through. The browser refuses only a click on a disabled button; a call to
        // showPopover() ignores the trigger. The event can be cancelled only for an open, and it runs before the other
        // beforetoggle listeners of this file, which then skip the open that was refused.
        page.addEventListener('beforetoggle', (event) => {
            const panel = event.target;
            if (!(panel instanceof HTMLElement)
                || !(native(panel).hasAttribute('data-quasar-menu') || native(panel).hasAttribute('data-quasar-popover')))
                return;

            // Firefox can move focus out of a popover before the toggle event, so note whether the panel held focus while
            // it is still open: the close handler uses this to return focus even after the browser moved it.
            if (event.newState === 'closed') {
                if (native(panel).contains(page.activeElement))
                    native(panel).dataset.quasarHadFocus = '1';
                return;
            }

            if (event.newState !== 'open')
                return;

            delete native(panel).dataset.quasarHadFocus;
            const trigger = triggerOf(panel);
            if (trigger && native(trigger).matches(':disabled, [aria-disabled="true"]'))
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
page.addEventListener("dragstart", event => {
    if (event.target instanceof Element && native(event.target).closest("[data-quasar-drag]"))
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
        if (native(element).getAttribute(name) !== value)
            native(element).setAttribute(name, value);
    };

    const removeAttr = (element, name) => {
        if (native(element).hasAttribute(name))
            native(element).removeAttribute(name);
    };

    const tipTextOf = (tip) => native(tip).querySelector(':scope > .quasar-tip-text');

    // The name a control already carries, from its aria-label, its labelledby targets, or its content.
    const nameOf = (control) => {
        const label = (native(control).getAttribute('aria-label') || '').trim();
        if (label)
            return label;

        const ids = (native(control).getAttribute('aria-labelledby') || '').split(/\s+/).filter((part) => part);
        if (ids.length > 0) {
            const text = ids.map((id) => (native(page.getElementById(id))?.textContent || '').trim())
                .filter((part) => part)
                .join(' ');
            if (text)
                return text;
        }

        return (native(control).textContent || '').trim();
    };

    // True when the wrapper has a name of its own, not counting the tooltip text or the label this script wrote.
    const hasOwnName = (tip, text) => {
        if (!native(tip).hasAttribute(named) && (native(tip).getAttribute('aria-label') || '').trim())
            return true;

        const ids = (native(tip).getAttribute('aria-labelledby') || '').split(/\s+/).filter((part) => part);
        for (const id of ids) {
            const reference = page.getElementById(id);
            if (reference && reference !== text && (native(reference).textContent || '').trim())
                return true;
        }

        for (const child of native(tip).children) {
            if (child === text || native(child).getAttribute('aria-hidden') === 'true')
                continue;
            if ((native(child).textContent || '').trim())
                return true;
            if (native(child).querySelector('img[alt]:not([alt=""])'))
                return true;
        }

        return false;
    };

    // An icon-only click wrapper has no name: the icon is aria-hidden and the tip text is aria-hidden too. Use the tip
    // text as the name instead, and drop the description so the same words are not read twice.
    const nameTheButton = (tip) => {
        const text = tipTextOf(tip);
        const label = text ? (native(text).textContent || '').trim() : '';
        if (!label || hasOwnName(tip, text)) {
            clearName(tip);
            if (text && native(text).id)
                setAttr(tip, 'aria-describedby', native(text).id);
            return;
        }

        setAttr(tip, 'aria-label', label);
        setAttr(tip, named, '');
        removeAttr(tip, 'aria-describedby');
    };

    const clearName = (tip) => {
        if (!native(tip).hasAttribute(named))
            return;

        removeAttr(tip, 'aria-label');
        removeAttr(tip, named);
    };

    const describe = (tip, control) => {
        const before = described.get(tip);
        const text = tipTextOf(tip);
        const id = text && native(text).id ? native(text).id : null;
        if (before && (before.control !== control || before.id !== id)) {
            const ids = (native(before.control).getAttribute('aria-describedby') || '').split(/\s+/).filter((part) => part && part !== before.id);
            if (ids.length > 0)
                setAttr(before.control, 'aria-describedby', ids.join(' '));
            else
                removeAttr(before.control, 'aria-describedby');
            described.delete(tip);
        }

        if (!control || control === tip || !id)
            return;

        // A tooltip that only repeats the control's name adds nothing as a description; leave it as the visual tip.
        const label = (native(text).textContent || '').trim();
        const name = nameOf(control);
        if (label && name && label.localeCompare(name, undefined, { sensitivity: 'accent' }) === 0)
            return;

        const ids = (native(control).getAttribute('aria-describedby') || '').split(/\s+/).filter((part) => part);
        if (!ids.includes(id)) {
            ids.push(id);
            setAttr(control, 'aria-describedby', ids.join(' '));
        }

        described.set(tip, { control, id });
    };

    const canFocus = (element) => !native(element).closest('.quasar-tip-text, [hidden], [inert]')
        && (typeof native(element).checkVisibility !== 'function' || native(element).checkVisibility());

    // The first wrapped element that can really take focus, or null.
    const firstFocusable = (tip) => {
        for (const candidate of native(tip).querySelectorAll(focusable)) {
            if (canFocus(candidate))
                return candidate;
        }

        return null;
    };

    // What the user sees: Visible="false" (is-off) keeps it closed; Visible="true" (is-open) or a click opens it.
    const isShown = (tip) => !native(tip).classList.contains('is-off')
        && (native(tip).classList.contains('is-open') || native(tip).hasAttribute(open));

    // A wrapped control with a popup of its own (a menu trigger, a button with Expanded) owns aria-expanded: the tooltip leaves
    // it alone and only writes the state on controls it marked as its own.
    const ownMark = 'data-quasar-tip-expanded';
    const ownsExpanded = (control) => native(control).hasAttribute('aria-haspopup')
        || (native(control).hasAttribute('aria-expanded') && !native(control).hasAttribute(ownMark));

    const sync = (tip) => {
        const control = controls.get(tip);
        if (!control)
            return;

        if (control !== tip && !native(control).hasAttribute(ownMark) && ownsExpanded(control))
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
        if (!native(tip).querySelector(':scope > .quasar-tip-text')) {
            release(tip);
            return null;
        }

        const control = firstFocusable(tip);
        const previous = controls.get(tip);
        if (previous && previous !== tip && previous !== control && native(previous).hasAttribute(ownMark)) {
            removeAttr(previous, 'aria-expanded');
            removeAttr(previous, ownMark);
        }

        if (control) {
            if (native(tip).hasAttribute('role') || native(tip).hasAttribute('tabindex'))
                setAttr(tip, stripped, '');

            removeAttr(tip, 'tabindex');
            removeAttr(tip, 'role');
            removeAttr(tip, 'aria-expanded');
        } else if (native(tip).hasAttribute(stripped)) {
            removeAttr(tip, stripped);
            setAttr(tip, 'tabindex', '0');
            setAttr(tip, 'role', 'button');
        }

        const carrier = control ?? (native(tip).hasAttribute('role') ? tip : null);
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
        if (control && control !== tip && native(control).hasAttribute(ownMark)) {
            removeAttr(control, 'aria-expanded');
            removeAttr(control, ownMark);
        }

        describe(tip, null);
        clearName(tip);
        const text = tipTextOf(tip);
        if (text && native(text).id)
            setAttr(tip, 'aria-describedby', native(text).id);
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

    const toggle = (tip) => setOpen(tip, !native(tip).hasAttribute(open));

    // A click tip is adopted; any other tip only describes its wrapped control (none when it has no text).
    const refresh = (tip) => {
        if (native(tip).matches(tipSelector))
            adopt(tip);
        else {
            clearName(tip);
            describe(tip, tipTextOf(tip) ? firstFocusable(tip) : null);
        }
    };

    // The tips an added node is, holds or sits inside.
    const collect = (node, found) => {
        if (native(node).matches(anyTip))
            found.add(node);

        // A node with no element children holds no tip below it.
        if (native(node).firstElementChild !== null)
            for (const tip of native(node).querySelectorAll(anyTip))
                found.add(tip);

        const host = native(native(node).parentElement)?.closest(anyTip);
        if (host)
            found.add(host);
    };

    // A click tip removed from the document gives up its place in the click state, so a detached subtree is not kept.
    const pruneOpened = () => {
        for (const tip of Array.from(opened)) {
            if (!native(tip).isConnected)
                opened.delete(tip);
        }
    };

    // Tips that Blazor draws or changes after the page loaded are handled as the change arrives: only tips themselves are
    // kept, never a queue of every added node, so a hidden tab (where animation frames do not run) holds nothing.
    // Attribute changes cover ShowOnClick turned on or off, Visible (the is-open and is-off classes, and aria-expanded that
    // Blazor writes back), and a wrapped control that becomes disabled or hidden. Writes here only happen when a value
    // changes, so the observer does not wake itself.
    const refreshWithin = (node) => {
        if (!(node instanceof Element))
            return;
        if (native(node).matches(anyTip))
            refresh(node);
        else
            for (const tip of native(node).querySelectorAll(anyTip))
                refresh(tip);
    };

    const startAdopting = () => {
        for (const tip of page.querySelectorAll(anyTip))
            refresh(tip);

        // A tip inside a closed disclosure, tab or popover is hidden when it is first seen; opening the ancestor
        // must let it adopt the control and describe it then, not only on the next Blazor render.
        page.addEventListener('toggle', event => refreshWithin(event.target), true);
        page.addEventListener('beforetoggle', event => refreshWithin(event.target), true);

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
                    const host = mutation.target instanceof Element ? native(mutation.target).closest(anyTip) : null;
                    if (host)
                        found.add(host);
                    continue;
                }

                const target = mutation.target;
                if (!(target instanceof Element))
                    continue;

                // A tip that stops being a click tip gives back what the click script set, then describes as any tip does.
                if (mutation.attributeName === 'data-quasar-tip-click' && native(target).classList.contains('quasar-tip')) {
                    if (!native(target).hasAttribute('data-quasar-tip-click'))
                        release(target);
                    found.add(target);
                    continue;
                }

                const tip = native(target).closest(anyTip);
                if (tip)
                    found.add(tip);
                else if (['hidden', 'inert', 'open', 'class', 'style'].includes(mutation.attributeName)
                    && native(target).querySelector(anyTip) !== null) {
                    for (const inside of native(target).querySelectorAll(anyTip))
                        found.add(inside);
                }
            }

            pruneOpened();

            for (const tip of found) {
                if (native(tip).isConnected && native(tip).matches(anyTip))
                    refresh(tip);
            }
        }).observe(page.body, {
            childList: true,
            subtree: true,
            attributes: true,
            // aria-describedby too: Blazor writing a control's own description would drop the tip's id, which adopt restores
            // (it writes only when the id is missing, so its own write does not start another round).
            attributeFilter: ['data-quasar-tip-click', 'class', 'aria-expanded', 'aria-describedby', 'disabled', 'hidden', 'inert', 'open', 'style'],
        });
    };

    if (page.readyState === 'loading')
        page.addEventListener('DOMContentLoaded', startAdopting);
    else
        startAdopting();

    // A click inside the tooltip text itself leaves it as it is, so the text can be read and selected.
    page.addEventListener('click', (event) => {
        if (!(event.target instanceof Element))
            return;

        const tip = native(event.target).closest('.quasar-tip[data-quasar-tip-click]');
        if (!tip || native(event.target).closest('.quasar-tip-text'))
            return;

        toggle(tip);
    });

    // When the wrapper is the tab stop, Enter and Space on it do what a click does. (A wrapped button clicks by itself.)
    page.addEventListener('keydown', (event) => {
        if ((event.key !== 'Enter' && event.key !== ' ') || event.defaultPrevented)
            return;

        const tip = event.target instanceof Element ? native(event.target).closest('.quasar-tip[data-quasar-tip-click]') : null;
        if (tip && event.target === tip) {
            event.preventDefault();
            toggle(tip);
        }
    });

    // A press anywhere else closes the tips that a click opened.
    page.addEventListener('pointerdown', (event) => {
        for (const tip of opened) {
            if (!native(tip).isConnected) {
                opened.delete(tip);
            } else if (!(event.target instanceof Node) || !native(tip).contains(event.target)) {
                setOpen(tip, false);
            }
        }
    });

    // Escape closes every tooltip that a click opened and keeps an enclosing dialog open for that press.
    // (A tooltip pinned open with Visible="true" is not touched.)
    page.addEventListener('keydown', (event) => {
        if (event.key !== 'Escape' || opened.size === 0)
            return;

        // Only a press made inside an open tip (focus on its control or the wrapper) is the tip's: an Escape meant for a menu or
        // dialog elsewhere is left to that popup. A press on the page itself (focus on the body, which is where a mouse click
        // on a button leaves it in some browsers) dismisses the tips a click opened.
        const target = event.target instanceof Node ? event.target : null;
        const onPage = target === page.body || target === page.documentElement;
        let closed = false;
        for (const tip of Array.from(opened)) {
            if (!native(tip).isConnected) {
                opened.delete(tip);
                continue;
            }

            if (!onPage && (!target || !native(tip).contains(target)))
                continue;

            if (native(tip).hasAttribute(open))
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
        Array.from(native(menu).querySelectorAll('[role="menuitem"]:not(:disabled)'))
            .filter((item) => native(item).closest('[data-quasar-menu]') === menu);

    // The text a user sees and types against: an icon drawn from a font ligature is not part of it.
    const visibleText = (node) => {
        let text = '';
        for (const child of native(node).childNodes) {
            if (native(child).nodeType === Node.TEXT_NODE)
                text += child.textContent;
            else if (native(child).nodeType === Node.ELEMENT_NODE && !native(child).matches('.quasar-icon, [aria-hidden="true"]'))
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
        const panel = page.getElementById(id);
        return panel instanceof HTMLElement && window.quasarUi.isPopoverOpen(panel);
    };

    // Opens or closes a popover from code (Open="true" / Open="false"). Answers whether it is open afterwards, so the
    // component can tell the page when the browser refused: null when there is no such popover.
    window.quasarUi.setPopoverOpen = (id, open) => {
        const panel = page.getElementById(id);
        if (!(panel instanceof HTMLElement))
            return null;

        try {
            const isOpen = native(panel).matches(':popover-open');
            if (open && !isOpen)
                native(panel).showPopover();
            else if (!open && isOpen)
                native(panel).hidePopover();
        } catch {
            // A popover that is not connected cannot be shown, and one whose trigger is disabled is refused by the beforetoggle
            // listener in installControlBehaviour: the answer below says so.
        }

        return window.quasarUi.isPopoverOpen(panel);
    };

    // Items of a lazy menu arrive after it opened, so the first one gets focus here.
    window.quasarUi.menuFocusFirst = (id) => {
        const menu = page.getElementById(id);
        if (!(menu instanceof HTMLElement) || !window.quasarUi.isPopoverOpen(menu) || native(menu).dataset.quasarHoverOpen)
            return;

        itemTexts.delete(menu);
        const first = popoverItems(menu)[0];
        if (first)
            native(first).focus();
    };

    // The toggle event does not bubble, so listen while it is captured. This is a second listener beside the one
    // that already sets aria-expanded and moves focus; it only reports and tidies up.
    page.addEventListener('toggle', (event) => {
        const panel = event.target;
        if (!(panel instanceof HTMLElement))
            return;

        const open = event.newState === 'open';
        itemTexts.delete(panel);

        // The menu/popover focus return is handled by the first toggle listener (installControlBehaviour), which now
        // covers menus as well as popovers; there is no lazy-only special case here.

        const reference = observers.get(native(panel).id);
        if (reference)
            reference.invokeMethodAsync('OnToggled', open).catch(() => { /* the component is gone */ });
    }, true);

    // Type-ahead in menus: typing letters moves focus to the next enabled item whose text starts with them.
    // Typing the same letter again steps through the items that start with it. The typed text resets after half a second.
    page.addEventListener('keydown', (event) => {
        if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || typeof event.key !== 'string' || event.key.length !== 1)
            return;

        const target = event.target;
        if (!(target instanceof Element) || native(target).closest('input, textarea, select, [contenteditable="true"]'))
            return;

        const menu = native(target).closest('[data-quasar-menu]');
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
        const current = list.indexOf(page.activeElement);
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
                native(list[index]).focus();
                return;
            }
        }
    });

    // A button also activates when the space key is released; while text is being typed that must not happen.
    page.addEventListener('keyup', (event) => {
        if (event.key !== ' ' || !spaceTyped)
            return;

        spaceTyped = false;
        if (event.target instanceof Element && native(event.target).closest('[data-quasar-menu]'))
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
        if (state.trigger && native(state.trigger).isConnected)
            return state.trigger;

        // The trigger is outside the menu: a context menu's own items name the menu in popovertarget (to close it), and a menu
        // is never fitted against its own item.
        const id = native(menu).id;
        let trigger = null;
        if (id) {
            for (const candidate of page.querySelectorAll(`[popovertarget="${CSS.escape(id)}"]`)) {
                if (candidate instanceof HTMLElement && !native(menu).contains(candidate)) {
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
            native(menu).style.removeProperty(property);
            return;
        }

        const box = native(trigger).getBoundingClientRect();
        const height = page.documentElement.clientHeight;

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
        if (native(menu).style.getPropertyValue(property) !== value)
            native(menu).style.setProperty(property, value);
    };

    let listening = false;

    // The watched menus that still exist and are open; the others are dropped.
    const each = (action) => {
        for (const ref of Array.from(open)) {
            const menu = ref.deref();
            if (!menu || !native(menu).isConnected || !window.quasarUi.isPopoverOpen(menu)) {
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
                if (menu && native(menu).contains(target))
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
    page.addEventListener('beforetoggle', (event) => {
        const menu = event.target;
        if (event.defaultPrevented || !(menu instanceof HTMLElement) || !native(menu).hasAttribute('data-quasar-menu') || native(menu).classList.contains('quasar-submenu'))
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
                    if (state.value && native(menu).style.getPropertyValue(property) !== state.value)
                        native(menu).style.setProperty(property, state.value);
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
    page.addEventListener('keydown', (event) => {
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

        if (event.key === openKey && native(target).matches('[data-quasar-submenu]')) {
            event.preventDefault();
            const panel = page.getElementById(native(target).getAttribute('aria-controls') || '');
            if (native(target).getAttribute('aria-expanded') !== 'true' || !panel || !popoverOpen(panel)) {
                native(target).click();
                return;
            }

            // Already open (a mouse hover opened it, or focus came back to its item): the key moves into it, as a click
            // on the item does, and a hover-opened submenu stays open once the keyboard is in it.
            delete native(panel).dataset.quasarHoverOpen;
            const first = native(panel).querySelector('[role="menuitem"]:not(:disabled)');
            if (first)
                native(first).focus();
            return;
        }

        // In a text field the arrow keys move the caret (a submenu holds arbitrary content, a field among it).
        if (event.key === closeKey && !native(target).closest('input, textarea, select, [contenteditable="true"]')) {
            const menu = native(target).closest('[data-quasar-menu]');
            const parent = menu ? native(native(menu).parentElement)?.closest('[data-quasar-menu]') : null;
            if (menu && parent) {
                event.preventDefault();
                try {
                    native(menu).hidePopover();
                } catch {
                    // A menu that is not a popover, or one that has left the page, has nothing to close.
                }

                const owner = window.quasarUi.popoverOwner(menu);
                if (owner instanceof HTMLElement && native(owner).getAttribute('popovertarget') === native(menu).id)
                    native(owner).focus();
            }
        }
    });

    page.addEventListener('pointerover', (event) => {
        if (event.pointerType !== 'mouse' || !(event.target instanceof Element))
            return;

        const row = native(event.target).closest('[role="menuitem"]');
        if (!row)
            return;

        // Resting on another item of the same menu closes the submenus that hovering opened.
        const menu = native(row).closest('[data-quasar-menu]');
        if (menu) {
            native(menu).querySelectorAll('[data-quasar-submenu]').forEach((other) => {
                const panel = other !== row ? page.getElementById(native(other).getAttribute('aria-controls') || '') : null;
                if (!panel || !native(panel).dataset.quasarHoverOpen || !popoverOpen(panel))
                    return;

                try {
                    native(panel).hidePopover();
                } catch {
                    // A menu that is not a popover, or one that has left the page, has nothing to close.
                }
            });
        }

        // A disabled submenu item does not open its submenu by hovering either.
        if (!hasPopovers || !native(row).matches('[data-quasar-submenu]') || native(row).matches(':disabled, [aria-disabled="true"]'))
            return;

        const panel = page.getElementById(native(row).getAttribute('aria-controls') || '');
        if (!panel || popoverOpen(panel))
            return;

        native(panel).dataset.quasarHoverOpen = '1';
        try {
            native(panel).showPopover();
        } catch {
            // A menu that is not a popover, or one that has left the page, cannot be opened.
            delete native(panel).dataset.quasarHoverOpen;
        }
    });

    // A click on a submenu item that hovering has already opened keeps it open and moves into it.
    page.addEventListener('click', (event) => {
        const item = event.target instanceof Element ? native(event.target).closest('[data-quasar-submenu]') : null;
        const panel = item ? page.getElementById(native(item).getAttribute('aria-controls') || '') : null;
        if (!panel || !native(panel).dataset.quasarHoverOpen || !popoverOpen(panel))
            return;

        event.preventDefault();
        delete native(panel).dataset.quasarHoverOpen;
        const first = native(panel).querySelector('[role="menuitem"]:not(:disabled)');
        if (first)
            native(first).focus();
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
        page.addEventListener(name, (event) => { pointerIsDown = event.type === 'pointerdown'; }, true);
    // A release can be lost (the window lost focus during the press), and a keyboard-origin context menu (the menu key,
    // Shift+F10) would then wait for a release that never comes. A key press or a lost focus means no press is in progress,
    // and a menu still waiting for the release is dropped, so an unrelated later release does not open it.
    page.addEventListener('keydown', () => { pointerIsDown = false; cancelPendingMenu?.(); }, true);
    window.addEventListener('blur', () => { pointerIsDown = false; cancelPendingMenu?.(); });

    page.addEventListener('contextmenu', (event) => {
        const target = event.target;
        const region = target instanceof Element ? native(target).closest('[data-quasar-context]') : null;
        if (!region || native(target).closest('input, textarea, select, [contenteditable="true"]'))
            return;

        // Without popovers there is no menu to show: the browser's own menu stays.
        const menu = hasPopovers ? page.getElementById(native(region).getAttribute('data-quasar-context')) : null;
        if (!(menu instanceof HTMLElement))
            return;

        event.preventDefault();
        let x = event.clientX;
        let y = event.clientY;
        if (!x && !y) {
            const box = native(target).getBoundingClientRect();
            x = box.left + 8;
            y = box.bottom;
        }

        const place = (left, top) => {
            native(menu).style.setProperty('--quasar-x', `${Math.max(4, left)}px`);
            native(menu).style.setProperty('--quasar-y', `${Math.max(4, top)}px`);
        };
        const open = () => {
            place(x, y);
            const wasOpen = popoverOpen(menu);
            // Only a closed menu records its opener; a second open while it is already showing would record a menu item
            // and focus that hidden item on close. A right click does not always focus its target, so the target (or its
            // nearest focusable ancestor) is the opener; the element focused before the click is only the fallback.
            if (!wasOpen) {
                const focusable = target instanceof Element
                    ? native(target).closest('button:not(:disabled), a[href], [tabindex], summary, audio[controls], video[controls], input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [contenteditable="true"]')
                    : null;
                const opener = focusable instanceof HTMLElement
                    ? focusable
                    : page.activeElement instanceof HTMLElement
                        && page.activeElement !== page.body
                        && !native(menu).contains(page.activeElement)
                        ? page.activeElement
                        : null;
                contextReturnFocus.set(menu, opener && !native(menu).contains(opener) ? opener : null);
            }
            try {
                if (wasOpen)
                    native(menu).hidePopover();
                native(menu).showPopover();
            } catch {
                // A menu that is not a popover, or one removed before the deferred open ran, cannot be shown.
                return;
            }

            // Keep the menu inside the window.
            const box = native(menu).getBoundingClientRect();
            place(x + Math.min(0, window.innerWidth - box.right - 4), y + Math.min(0, window.innerHeight - box.bottom - 4));
        };

        cancelPendingMenu?.();
        if (pointerIsDown) {
            const stopWaiting = () => {
                page.removeEventListener('pointerup', afterPress, true);
                page.removeEventListener('pointercancel', afterPress, true);
                cancelPendingMenu = null;
            };
            const afterPress = () => {
                stopWaiting();
                setTimeout(open, 0);
            };
            cancelPendingMenu = stopWaiting;
            page.addEventListener('pointerup', afterPress, true);
            page.addEventListener('pointercancel', afterPress, true);
        } else {
            open();
        }
    });

    // Choosing an item closes the whole chain of menus it sits in, not only the innermost one.
    page.addEventListener('click', (event) => {
        const item = event.target instanceof Element
            ? native(event.target).closest('[role="menuitem"]:not([data-quasar-submenu])')
            : null;
        if (!item)
            return;

        for (let menu = native(item).closest('[data-quasar-menu]'); menu; menu = native(native(menu).parentElement)?.closest('[data-quasar-menu]')) {
            if (popoverOpen(menu))
                native(menu).hidePopover();
        }
    });

    // Touch tooltips: a long press shows the tooltip for a few seconds.
    let showTimer = 0;
    let hideTimer = 0;
    page.addEventListener('pointerdown', (event) => {
        page.querySelectorAll('.quasar-tip.is-touch-open').forEach((tip) => {
            if (!(event.target instanceof Node) || !native(tip).contains(event.target))
                native(tip).classList.remove('is-touch-open');
        });

        clearTimeout(showTimer);
        if (event.pointerType !== 'touch' || !(event.target instanceof Element))
            return;

        const tip = native(event.target).closest('.quasar-tip');
        if (!tip)
            return;

        showTimer = setTimeout(() => {
            native(tip).classList.add('is-touch-open');
            clearTimeout(hideTimer);
            hideTimer = setTimeout(() => native(tip).classList.remove('is-touch-open'), 3000);
        }, 450);
    });
    ['pointerup', 'pointercancel'].forEach((name) =>
        page.addEventListener(name, () => clearTimeout(showTimer)));
})();

// Right-to-left keyboard: a control that moves with the left and right arrow keys marks its key root with
// data-quasar-mirror-keys. When the page around it really is right to left (the computed direction, not the language),
// the two arrow keys are swapped before the control sees them, so "right" always means "towards the next item on
// screen". Typing in a field, menus and slide content keep their own keys.
(function installKeyMirroring() {
    const swapped = { ArrowLeft: 'ArrowRight', ArrowRight: 'ArrowLeft' };
    const own = 'input:not([type="radio"]):not([type="checkbox"]):not([type="button"]), textarea, select, [contenteditable="true"], [data-quasar-menu], [popover], .quasar-carousel-slide, .quasar-tree-label';

    page.addEventListener('keydown', (event) => {
        // Only a real key press is swapped. The copy sent below is not trusted, so it is not swapped again.
        if (!event.isTrusted || !(event.key in swapped) || !(event.target instanceof Element))
            return;

        // Alt, Ctrl and Meta with an arrow are the browser's (history) or the screen reader's, so they are left alone.
        if (event.altKey || event.ctrlKey || event.metaKey)
            return;

        // Only a field, menu or slide inside the control keeps its own keys. One around the control (a tab bar in a
        // popover or a menu) does not: the control's keys are still swapped.
        const host = native(event.target).closest('[data-quasar-mirror-keys]');
        const inner = native(event.target).closest(own);
        if (!host || (inner && native(host).contains(inner)) || getComputedStyle(host).direction !== 'rtl')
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
        // The copy already says "towards the next item on screen". Script listeners that turn the arrow keys round for a
        // right-to-left page themselves (cell movement, column resizing) read this mark and do not turn them again.
        copy.quasarMirrored = true;
        native(event.target).dispatchEvent(copy);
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
            for (let node = target; node && node !== summary; node = native(node).parentElement) {
                if (native(node).matches(nativeControls))
                    return 'native';
                if (native(node).matches(customControls) || (native(node).hasAttribute('tabindex') && native(node).tabIndex >= 0))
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
        page.addEventListener('mousedown', (event) => {
            const summary = event.target instanceof Element ? native(event.target).closest('summary.quasar-disclosure-summary') : null;
            selectedAtPress = !!summary && summarySelected(summary);
        }, true);
        page.addEventListener('click', (event) => {
            const target = event.target;
            if (!(target instanceof Element))
                return;
            const summary = native(target).closest('summary.quasar-disclosure-summary');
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
    page.addEventListener('toggle', (event) => {
        const details = event.target;
        if (!(details instanceof HTMLDetailsElement) || !details.classList.contains('quasar-disclosure'))
            return;
        if (details.open !== (details.getAttribute('data-quasar-open') === 'true'))
            (details.querySelector(':scope > summary') ?? details).dispatchEvent(new CustomEvent(details.open ? 'quasardisclosureopen' : 'quasardisclosureclose', { bubbles: true }));
    }, true);
})();

// ------------------------------------------------------------------
// Table family (A4): saved views, column resizing, cell navigation,
// windowing, column moves and row click isolation.
// ------------------------------------------------------------------
(function installTableHelpers() {
    window.quasarUi = window.quasarUi || {};

    // Saves text as a file. The link is clicked from a blob URL and released at once.
    window.quasarUi.downloadText = (name, text, type) => {
        const url = URL.createObjectURL(new Blob([text], { type }));
        const link = page.createElement('a');
        link.href = url;
        link.download = name;
        link.hidden = true;
        page.body.append(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    };

    // The host adds the panel's address in front of its own storage keys (quasar-configs.js, panelStorageKey), so two panels on
    // one origin do not share them. The saved table views use the same prefix: the same StateKey in two panels is two views.
    // The host's own page, served from the root, keeps the key as it is. A page without that script uses the same rule here.
    const panelKey = (key) => typeof window.panelStorageKey === 'function'
        ? window.panelStorageKey(key)
        : (new URL(page.baseURI).pathname === '/' ? key : page.baseURI + key);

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

    // Keeps a spanning row's colspan equal to the columns actually visible. Priority hiding is a CSS media query, so the
    // component's colspan (which cannot know the viewport) is narrowed here after each render and on every resize.
    const visibleCells = (row) => {
        let count = 0;
        for (const cell of row.children) {
            if ((cell.tagName === "TD" || cell.tagName === "TH") && !cell.hidden && cell.getClientRects().length > 0)
                count++;
        }

        return count;
    };

    const syncSpans = (table) => {
        // A normal row gives the body layout. With only an edit row drawn, the heading row is the same
        // one-cell-per-column reference; the old Razor colspan would otherwise count priority-hidden columns.
        const reference = table.querySelector("tbody tr:not(.quasar-table-group):not(.quasar-table-detail):not(.quasar-window-spacer):not(.quasar-table-placeholder):not([data-quasar-editing])");
        const heading = table.querySelector("thead tr:last-child");
        const visible = reference ? visibleCells(reference) : heading ? visibleCells(heading) : 0;
        if (visible === 0)
            return;

        table.querySelectorAll("td[data-quasar-span], th[data-quasar-span]").forEach((cell) => {
            if (cell.closest("table") === table && cell.colSpan !== visible)
                cell.colSpan = visible;
        });
    };

    window.quasarUi.syncTableSpans = (host) => {
        const table = host instanceof Element
            ? (host.matches("table.quasar-table") ? host : host.querySelector("table.quasar-table"))
            : null;
        if (table)
            syncSpans(table);
    };

    let spansFrame = 0;
    window.addEventListener("resize", () => {
        if (spansFrame)
            return;

        spansFrame = requestAnimationFrame(() => {
            spansFrame = 0;
            page.querySelectorAll("table.quasar-table").forEach(syncSpans);
        });
    }, { passive: true });
})();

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

    // A fixed layout keeps the other columns where they are, so every heading gets its current width first. The widths are
    // measured before the fixed layout is applied: applying it first makes every column the same width, and those equal
    // widths would then be pinned.
    const freeze = (heading) => {
        const table = heading.closest('table');
        if (!table)
            return;

        // A fixed layout takes the column widths from the first row only, and with a group heading row that row holds the
        // headings that span several columns, so a width set on a heading below them would do nothing. Such a table keeps
        // the automatic layout, where the widths pinned below hold in every row. The group row itself is not pinned: a width
        // on a heading that spans columns would stop one of its columns from getting narrower.
        const grouped = table.querySelector('thead tr.quasar-table-groups') !== null;
        const measured = [];
        table.querySelectorAll(grouped ? 'thead tr:not(.quasar-table-groups) th' : 'thead th').forEach((cell) => {
            // A heading that is not drawn (hidden, or hidden by the narrow-window rules of its priority) measures nothing and
            // must not be pinned to the minimum: it would keep that width when the window grows again.
            if (!cell.hidden && cell.getClientRects().length > 0 && !cell.style.width)
                measured.push([cell, cell.getBoundingClientRect().width]);
        });

        table.classList.add('is-resized');
        keepResizedClasses(table);
        table.classList.toggle('is-resized-auto', grouped);
        // Every width was measured before any is set: setting one moves the others.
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

    page.addEventListener('pointerdown', (event) => {
        const handle = event.target instanceof Element ? native(event.target).closest('.quasar-table-resize') : null;
        const heading = handle ? native(handle).closest('th') : null;
        if (!handle || !heading || event.button !== 0)
            return;

        freeze(heading);
        drag = { heading, handle, pointer: event.pointerId, startX: event.clientX, startWidth: heading.getBoundingClientRect().width, flip: isRtl(heading) ? -1 : 1 };
        native(handle).setPointerCapture(event.pointerId);
        event.preventDefault();
    });

    page.addEventListener('pointermove', (event) => {
        if (drag && event.pointerId === drag.pointer)
            setWidth(drag.heading, drag.startWidth + (event.clientX - drag.startX) * drag.flip);
    });

    const finish = (event) => {
        if (drag && event.pointerId === drag.pointer)
            drag = null;
    };
    page.addEventListener('pointerup', finish);
    page.addEventListener('pointercancel', finish);

    page.addEventListener('keydown', (event) => {
        const handle = event.target instanceof Element ? native(event.target).closest('.quasar-table-resize') : null;
        const heading = handle ? native(handle).closest('th') : null;
        if (!heading || event.altKey || (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight'))
            return;

        event.preventDefault();
        freeze(heading);
        // A key the mirroring already swapped (the heading is reorderable) is not swapped twice.
        const step = (event.shiftKey ? 50 : 10) * (event.key === 'ArrowRight' ? 1 : -1) * (isRtl(heading) && event.quasarMirrored !== true ? -1 : 1);
        setWidth(heading, heading.getBoundingClientRect().width + step);
    });
})();

(function installCellNavigation() {
    const visible = (element) => !native(element).hidden && native(element).getClientRects().length > 0;
    const rowsOf = (host) => Array.from(native(host).querySelectorAll('tr')).filter((row) => visible(row) && !row.classList.contains('quasar-window-spacer'));
    const cellsOf = (row) => Array.from(native(row).children).filter((cell) =>
        (cell.tagName === 'TD' || cell.tagName === 'TH') && visible(cell) && !cell.classList.contains('quasar-window-spacer'));
    const isRtl = (element) => getComputedStyle(element).direction === 'rtl';
    const inner = 'button, a[href], input:not([type="hidden"]), select, textarea, [tabindex]:not([tabindex="-1"])';
    // An open popover (a menu) or a click-opened tooltip inside the cell, around the target, closes on Escape itself; the
    // tooltip script runs after this one, so its open mark is still there. (A table that sits in a popover is not one.)
    const escapeClosesPopup = (target, cell) => {
        let popover = null;
        try {
            popover = native(target).closest(':popover-open');
        } catch { /* a browser without :popover-open has no popover to close */ }

        const tip = native(target).closest('.quasar-tip[data-quasar-tip-open]');
        return (popover !== null && cell.contains(popover)) || (tip !== null && cell.contains(tip));
    };

    const focusCell = (host, cell) => {
        native(host).querySelectorAll('[data-quasar-cell-active]').forEach((previous) => {
            native(previous).removeAttribute('data-quasar-cell-active');
            native(previous).tabIndex = -1;
        });
        native(cell).tabIndex = 0;
        native(cell).setAttribute('data-quasar-cell-active', '');
        native(cell).focus();
    };

    // The wrapper and the active cell are both tab stops, so tabbing back into the table from before it would land on the
    // wrapper and the next arrow key would start from the first cell. The wrapper hands focus to the cell that was active
    // instead, which keeps the reader's place. Focus that comes from inside the table (Shift+Tab out of the cell) is not
    // sent back, so the table can still be left backwards.
    page.addEventListener('focusin', (event) => {
        const host = event.target;
        if (!(host instanceof Element) || !native(host).matches('[data-quasar-cellnav]'))
            return;

        if (event.relatedTarget instanceof Node && native(host).contains(event.relatedTarget))
            return;

        // A row can hold another table with an active cell of its own.
        const active = Array.from(native(host).querySelectorAll('[data-quasar-cell-active]'))
            .find((cell) => native(cell).closest('[data-quasar-cellnav]') === host);
        if (active && native(active).isConnected && visible(active))
            native(active).focus();
    });

    // A windowed table draws only the rows (or record columns) in view, so a key can name an item that is not in the page
    // yet. The table marks itself with data-quasar-win-count (how many items there are) and data-quasar-win-axis. The
    // keys then scroll the item into view, wait for the table to draw it (a server table may have to fetch it first), and
    // focus the cell there. Items that are already drawn are reached the ordinary way.
    const windowOf = (host) => {
        const table = native(host).querySelector('table[data-quasar-win-count]');
        if (!table)
            return null;

        const total = Number(table.getAttribute('data-quasar-win-count'));
        return Number.isFinite(total) && total > 0 ? { table, total, axis: table.getAttribute('data-quasar-win-axis') === 'x' ? 'x' : 'y' } : null;
    };

    const itemIndex = (win, element) => win.axis === 'y'
        ? Number(native(element).getAttribute('data-quasar-win-index'))
        : Number(native(element).getAttribute('aria-colindex')) - 2;

    // Indexes of the items drawn with their data (a placeholder is a row still being fetched).
    const drawnItems = (win) => Array.from(win.table.querySelectorAll(win.axis === 'y'
        ? 'tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)'
        : 'thead th[data-quasar-win-index]')).map((element) => itemIndex(win, element));

    const pause = () => new Promise((resolve) => requestAnimationFrame(() => setTimeout(resolve, 50)));

    // One reach per table: a key press replaces the loop an earlier press started, so holding a key at the last drawn row
    // starts one loop and not one more per key repeat. The loop also stops when its table has left the page.
    const pendingReach = new WeakMap();

    // Scrolls until the item is drawn, then focuses the cell. Gives up after a few seconds; the reader's own scroll wins
    // when they scroll or move focus in the meantime.
    const reachItem = async (host, win, cell, targetIndex, columnIndex) => {
        const token = {};
        pendingReach.set(host, token);
        const scroller = native(host).querySelector('.quasar-table-viewport') ?? host;
        const row = cell.parentElement;
        const startFocus = page.activeElement;
        const rtl = isRtl(scroller);
        const deadline = performance.now() + 5000;

        while (native(host).isConnected && performance.now() < deadline) {
            if (pendingReach.get(host) !== token)
                return;

            if (page.activeElement !== startFocus && page.activeElement !== page.body)
                return;

            let found;
            if (win.axis === 'y') {
                found = win.table.querySelector('tbody tr[data-quasar-win-index="' + CSS.escape(String(targetIndex)) + '"]:not(.quasar-table-placeholder)');
                if (found) {
                    const list = cellsOf(found);
                    found = list[Math.min(Math.max(columnIndex, 0), list.length - 1)] ?? null;
                }
            } else {
                found = native(row).querySelector('[aria-colindex="' + CSS.escape(String(targetIndex + 2)) + '"]');
            }

            if (found) {
                focusCell(host, found);
                native(found).scrollIntoView({ block: 'nearest', inline: 'nearest' });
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
                    const view = win.axis === 'y' ? native(scroller).clientHeight : native(scroller).clientWidth;
                    delta = Math.sign(delta) * Math.min(Math.abs(delta), Math.max(view, size) * 20);
                    if (win.axis === 'y')
                        native(scroller).scrollTop += delta;
                    else
                        native(scroller).scrollLeft += delta * (rtl ? -1 : 1);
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
        if (native(own).hasAttribute(win.axis === 'y' ? 'data-quasar-win-index' : 'aria-colindex'))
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

    page.addEventListener('keydown', (event) => {
        const target = event.target;
        if (!(target instanceof Element) || event.altKey || event.metaKey)
            return;

        const host = native(target).closest('[data-quasar-cellnav]');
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

        const cell = native(target).closest('td, th');
        if (!cell || !native(host).contains(cell))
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
                    native(control).focus();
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
    page.addEventListener('click', (event) => {
        const target = event.target;
        const host = target instanceof Element ? native(target).closest('[data-quasar-cellnav]') : null;
        const cell = host && target instanceof Element ? native(target).closest('td, th') : null;
        if (!host || !cell || !native(host).contains(cell) || cell.classList.contains('quasar-window-spacer'))
            return;

        const control = target === cell ? null : native(target).closest(inner);
        if (control && control !== cell && cell.contains(control))
            return;

        focusCell(host, cell);
    });
})();

(function installWindowing() {
    window.quasarUi = window.quasarUi || {};
    const watchers = new Map();

    const sizeOf = (element, axis) => axis === 'x' ? native(element).clientWidth : native(element).clientHeight;
    const offsetOf = (element, axis) => axis === 'x' ? Math.abs(native(element).scrollLeft) : native(element).scrollTop;

    const detach = (id) => {
        const watcher = watchers.get(id);
        if (!watcher)
            return;

        native(watcher.element).removeEventListener('scroll', watcher.onScroll);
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
            const element = page.getElementById(id);
            if (!element)
                return;

            const horizontal = axis === 'x';
            const watcher = { element, frame: 0, observer: null, mutations: null, schedule: null, onScroll: null, busy: false, pending: false, anchor: null, anchorItem: null, sizes: new Map() };

            // The first item in view, and how far it sits from the edge. When the table draws other items and the content
            // moves, the scroll position is put back so that item stays where the reader sees it. The mutation observer
            // runs before the next paint, so nothing visibly jumps.
            const reaches = (rect, edge) => (horizontal ? rect.right : rect.bottom) > edge + 1;
            const neighbour = (item, step) => {
                for (let other = step > 0 ? native(item).nextElementSibling : native(item).previousElementSibling; other;
                    other = step > 0 ? native(other).nextElementSibling : native(other).previousElementSibling) {
                    if (native(other).hasAttribute('data-quasar-win-index'))
                        return other;
                }

                return null;
            };
            const setAnchor = (item, rect, edge) => {
                const offset = (horizontal ? rect.left : rect.top) - edge;
                if (watcher.anchor && item === watcher.anchorItem) {
                    watcher.anchor.offset = offset;
                    return;
                }

                watcher.anchorItem = item;
                watcher.anchor = { index: native(item).getAttribute('data-quasar-win-index'), offset };
            };
            const capture = () => {
                const box = native(element).getBoundingClientRect();
                const edge = horizontal ? box.left : box.top;

                // Start from the item that was first in view at the last scroll and move to its neighbours, so a scroll looks
                // at a few items instead of every drawn one. Items that are not siblings fall back to a full scan.
                let item = watcher.anchorItem;
                if (item && native(item).isConnected && native(element).contains(item) && native(item).hasAttribute('data-quasar-win-index')) {
                    let rect = native(item).getBoundingClientRect();
                    if (reaches(rect, edge)) {
                        for (let before = neighbour(item, -1); before; before = neighbour(item, -1)) {
                            const beforeRect = native(before).getBoundingClientRect();
                            if (!reaches(beforeRect, edge))
                                break;
                            item = before;
                            rect = beforeRect;
                        }

                        setAnchor(item, rect, edge);
                        return;
                    }

                    for (let after = neighbour(item, 1); after; after = neighbour(item, 1)) {
                        item = after;
                        rect = native(item).getBoundingClientRect();
                        if (reaches(rect, edge)) {
                            setAnchor(item, rect, edge);
                            return;
                        }
                    }
                }

                for (const candidate of native(element).querySelectorAll('[data-quasar-win-index]')) {
                    const rect = native(candidate).getBoundingClientRect();
                    if (reaches(rect, edge)) {
                        setAnchor(candidate, rect, edge);
                        return;
                    }
                }

                watcher.anchor = null;
                watcher.anchorItem = null;
            };

            const restore = () => {
                const anchor = watcher.anchor;
                if (!anchor)
                    return;

                // The index was read from the page, where cell markup could also have written the attribute: escaped, so an
                // odd value cannot make the selector throw and stop the scroll anchoring.
                const item = native(element).querySelector('[data-quasar-win-index="' + CSS.escape(String(anchor.index)) + '"]');
                if (!item)
                    return;

                const box = native(element).getBoundingClientRect();
                const rect = native(item).getBoundingClientRect();
                const delta = ((horizontal ? rect.left : rect.top) - (horizontal ? box.left : box.top)) - anchor.offset;
                if (Math.abs(delta) < 1)
                    return;

                if (horizontal)
                    native(element).scrollLeft += delta * (getComputedStyle(element).direction === 'rtl' ? -1 : 1);
                else
                    native(element).scrollTop += delta;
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
            native(element).addEventListener('scroll', watcher.onScroll, { passive: true });
            watchers.set(id, watcher);
            capture();
            report();
        },

        detach,

        // The sizes of the drawn items, as a flat list of index, size, index, size. Placeholders are not measured. A caller
        // that asks for changed sizes only gets the ones that differ from what the watcher last reported: the component keeps
        // them, and each pair otherwise costs an interop call, a SetSize call and a dictionary read per drawn row. Every item
        // is still measured, because a row's own content can change its height without the container resizing. `false`
        // reports every drawn item again, for a table that dropped its sizes (a new estimate, or a list that shrank). A caller
        // that says nothing (a list box) gets every item and leaves the cache alone.
        measure(id, axis, changedOnly) {
            const element = page.getElementById(id);
            const watcher = watchers.get(id);
            if (!element || sizeOf(element, axis) === 0) {
                // A hidden container measures nothing. Drop the remembered sizes when this is a table window, so the next
                // visible measurement reports every drawn item rather than skipping items whose old sizes are still cached.
                if (watcher && changedOnly !== undefined)
                    watcher.sizes.clear();

                return [];
            }

            const tracksSizes = watcher !== undefined && changedOnly !== undefined;
            if (tracksSizes && !changedOnly)
                watcher.sizes.clear();

            const result = [];
            native(element).querySelectorAll('[data-quasar-win-index]:not(.quasar-table-placeholder)').forEach((item) => {
                const rect = native(item).getBoundingClientRect();
                const index = Number(native(item).getAttribute('data-quasar-win-index'));
                const size = axis === 'x' ? rect.width : rect.height;

                if (tracksSizes) {
                    // The same half-pixel tolerance the component applies, so a skipped pair could not have changed it.
                    const reported = watcher.sizes.get(index);
                    if (changedOnly && reported !== undefined && Math.abs(reported - size) < 0.5)
                        return;

                    // A table scrolled through completely would keep one entry per item; the component has the same sizes,
                    // so the cache is dropped rather than held for ever. The next draw reports every drawn item once.
                    if (watcher.sizes.size > 20000)
                        watcher.sizes.clear();

                    watcher.sizes.set(index, size);
                }

                result.push(index, size);
            });
            return result;
        },
    };
})();

(function installColumnMoveKeys() {
    const arrows = new Set(['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown']);

    page.addEventListener('keydown', (event) => {
        if (!event.altKey || !arrows.has(event.key) || !(event.target instanceof Element))
            return;

        const heading = native(event.target).closest('[data-quasar-move-keys]');
        if (!heading)
            return;

        if (native(event.target).closest('input, select, textarea')) {
            event.stopPropagation();
            return;
        }

        event.preventDefault();
        // A heading in a right-to-left page moves visually the other way for the same left/right key. Alt+arrow is skipped
        // by the key mirroring, so the horizontal pair is swapped here.
        const rtl = getComputedStyle(heading).direction === 'rtl';
        const name = event.key === 'ArrowUp' ? 'up'
            : event.key === 'ArrowDown' ? 'down'
                : (event.key === 'ArrowLeft') === !rtl ? 'left' : 'right';
        // It bubbles to the document, where the component's event handler is delegated to; the heading acts on the arrows of
        // its own axis only.
        native(heading).dispatchEvent(new CustomEvent('quasarmovecolumn' + name, { bubbles: true }));
    }, true);
})();

/* Row click isolation for tables. A row of a table with OnRowClick carries data-quasar-row-click. A click inside it raises
   a quasarrowclick event on the row, which the table listens for through the onquasarrowclick attribute on the row,
   unless the click started in an interactive element of the row or ended a text selection. Only the elements in the
   list below are skipped by themselves; any other element that must not count as a row click carries
   data-quasar-no-row-click. */
(() => {
    // A symbol keeps the one-install guard out of the page's string globals, like the script's own installed marker.
    const rowClickInstalledKey = Symbol.for("quasar.ui.rowClick.installed");
    if (Object.prototype.hasOwnProperty.call(window, rowClickInstalledKey)) {
        return;
    }

    Object.defineProperty(window, rowClickInstalledKey, { value: true, configurable: true });

    const interactive = [
        'a[href]', 'button', 'input', 'select', 'textarea', 'label', 'summary', 'dialog', '[popover]',
        '[contenteditable=""]', '[contenteditable="true"]',
        '[role="button"]', '[role="link"]', '[role="menu"]', '[role="menuitem"]', '[role="menuitemcheckbox"]', '[role="menuitemradio"]',
        '[role="checkbox"]', '[role="radio"]', '[role="switch"]', '[role="tab"]', '[role="option"]', '[role="listbox"]', '[role="dialog"]',
        '[data-quasar-no-row-click]',
    ].join(',');

    page.addEventListener('click', (event) => {
        const target = event.target instanceof Element ? event.target : null;
        if (!target) {
            return;
        }

        const row = native(target).closest('tr[data-quasar-row-click]');
        if (!row) {
            return;
        }

        // An interactive element between the target and the row means the click was meant for that element.
        const hit = native(target).closest(interactive);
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

/* Toast focus restore: a toast can hold focus (its action or close button). When that toast is removed, the browser would
   drop the user on the document body. Return focus to the control that was focused last outside a toast, to its nearest
   ancestor that can take focus, or to a control focused before it, so closing a notification does not move the keyboard
   user to the top of the page. That includes focus that a script took from the toast and lost again, for example with a
   dialog that the action of the toast opened. Once the user leaves the toast, its removal does not move focus. */
(() => {
    // Taken from the prototypes, because a form field named like one of these members hides it on its form, and a form,
    // image or frame with such a name hides it on the document.
    const { closest, getRootNode, matches, querySelectorAll } = Element.prototype;
    const getterOf = (type, name) => Object.getOwnPropertyDescriptor(type.prototype, name).get;
    const parentElement = getterOf(Node, 'parentElement');
    const isConnected = getterOf(Node, 'isConnected');
    const isContentEditable = getterOf(HTMLElement, 'isContentEditable');
    const localName = getterOf(Element, 'localName');
    const shadowRoot = getterOf(Element, 'shadowRoot');
    const activeElement = getterOf(Document, 'activeElement');
    const body = getterOf(Document, 'body');
    const popoverOpen = window.quasarUi.isPopoverOpen;

    // Focusing one of these can open the on-screen keyboard. A frame gives focus back to the field used inside it, and a
    // label hands focus to its field.
    const opensKeyboard = 'iframe, label, textarea, input:not([type="button" i], [type="checkbox" i], [type="color" i],'
        + ' [type="file" i], [type="image" i], [type="radio" i], [type="range" i], [type="reset" i], [type="submit" i])';

    // The built-in elements that can have a shadow root, when they cannot take focus themselves.
    const shadowHosts = ':is(article, aside, blockquote, div, footer, h1, h2, h3, h4, h5, h6, header, main, nav, p, section,'
        + ' span):not([tabindex])';

    // The controls focused last outside a toast, the newest first, each followed by its ancestors. They are noted while the
    // control has focus: a removed one, such as the button of a deleted row, no longer knows where it was. An earlier
    // control is used when the later ones are gone without a trace, as the hidden text area of a clipboard copy, or when
    // neither they nor their ancestors can take focus. Weak references, so that removed parts of the page are not kept in
    // memory.
    let outside = [];
    const outsideLimit = 10;

    // The toast that has focus, or the dialog or control to which a script moved focus from a toast. Null when focus is
    // anywhere else. It stays the same when focus gets lost and the user did not do that.
    let holder = null;

    // For such a dialog or control: a weak reference to the toast, and the controls noted at that time.
    const origins = new WeakMap();

    // True from a Tab key or a press until focus has moved.
    let movedByUser = false;
    let lastInputWasTouch = false;
    const ignoredKeys = new Set();

    // Runs only while there is a holder. It watches the whole document, because the toast can also go with an element around
    // it, and each shadow root around a dialog, because the document does not see changes in there. The dialog can move to
    // another shadow root and a noted control to another place, so the roots and the ancestors are read again.
    const observer = new MutationObserver(() => {
        watch();
        const origin = origins.get(holder);
        if (origin) {
            origin.outside = origin.outside.map(readAgain);
        } else {
            outside = outside.map(readAgain);
        }

        followUp();
    });

    function hold(element) {
        holder = isToast(element) || origins.has(element) ? element : null;
        watch();
    }

    function watch() {
        observer.disconnect();
        for (let current = holder; current; current = hostOf(current)) {
            observer.observe(getRootNode.call(current), { childList: true, subtree: true });
        }
    }

    function isToast(element) {
        return element !== null && matches.call(element, '.quasar-toast');
    }

    // The target is the element that the document sees. The control can be inside its shadow root.
    function moveTo(target, control, byUser) {
        const toast = closest.call(target, '.quasar-toast');
        const dialog = around(control, 'dialog');
        const next = toast ?? dialog ?? control;
        if (next !== holder) {
            const origin = isToast(holder) ? { toast: new WeakRef(holder), outside } : origins.get(holder);
            if (toast) {
                outside = (origin?.toast.deref() === toast ? origin.outside : outside).map(readAgain);
            } else if (origin && !byUser) {
                origins.set(next, origin);
                dialog?.addEventListener('close', dialogClosed, true);
            } else if (!dialog) {
                origins.delete(control);
            } else if (origins.has(dialog)) {
                // A dialog keeps its origin until it closes. The user went to the page or to another toast and now comes
                // back, so the controls used there go first.
                const { toast: opener, outside: earlier } = origins.get(dialog);
                const since = outside.filter((path) => !path.some((reference) => reference.deref() === dialog));
                origins.set(dialog, { toast: opener, outside: [...since, ...earlier].slice(0, outsideLimit) });
            }

            hold(next);
        }

        remember(control);
    }

    // Focus is lost. What a script took from a toast goes back to it. A toast that is still there keeps its turn: its action
    // button is disabled while the action runs. Once the toast is gone, focus returns to the page.
    function followUp() {
        if (holder === null || hasFocus()
            || isConnected.call(holder) && matches.call(holder, 'dialog') && !isInClosedDialog(holder)) {
            return;
        }

        const origin = origins.get(holder);
        if (origin) {
            origins.delete(holder);
            outside = origin.outside;
            hold(origin.toast.deref() ?? null);
        }

        if (holder === null || !isConnected.call(holder)) {
            hold(null);
            restore();
        }
    }

    function hasFocus() {
        const active = innerActive();
        return active !== null && active !== body.call(document) && !isInClosedDialog(active);
    }

    // A control can stay the active element for a while after its dialog has closed. A dialog that is shown as a popover has
    // no open attribute.
    function isInClosedDialog(element) {
        const dialog = around(element, 'dialog:not([open])');
        return dialog !== null && !popoverOpen(dialog);
    }

    function innerActive() {
        let active = activeElement.call(document);
        while (active && shadowRoot.call(active)?.activeElement) {
            active = shadowRoot.call(active).activeElement;
        }

        return active;
    }

    function remember(control) {
        // A toast is no control to return to. One in a shadow root is not tracked, because the page cannot follow focus there.
        if (around(control, '.quasar-toast')) {
            return;
        }

        const earlier = outside.filter(([reference]) => {
            const element = reference?.deref();
            return element && element !== control && isConnected.call(element);
        });
        outside = [pathFrom(control), ...earlier].slice(0, outsideLimit);
    }

    function pathFrom(control) {
        const path = [];
        for (let element = control; element && element !== body.call(document); element = parentOf(element)) {
            path.push(new WeakRef(element));
        }

        return path;
    }

    // A control that is still in the page can have moved.
    function readAgain(path) {
        const control = path[0]?.deref();
        return control && isConnected.call(control) ? pathFrom(control) : path;
    }

    // Steps out of a shadow root to the element that hosts it.
    function parentOf(element) {
        return parentElement.call(element) ?? hostOf(element);
    }

    // Only a shadow root has a host. The document answers to that name too when it holds a form, image or frame called host.
    function hostOf(element) {
        const root = getRootNode.call(element);
        return root instanceof ShadowRoot ? root.host : null;
    }

    // Like closest, but goes on from a shadow root to its host.
    function around(element, selector) {
        for (let current = element; current; current = hostOf(current)) {
            const found = closest.call(current, selector);
            if (found) {
                return found;
            }
        }

        return null;
    }

    page.addEventListener('focusin', (event) => {
        if (event.target instanceof Element) {
            const byUser = movedByUser;
            movedByUser = false;
            moveTo(event.target, event.composedPath()[0], byUser);
        }
    }, true);

    page.addEventListener('focusout', (event) => {
        if (!(event.target instanceof Element)) {
            return;
        }

        // Moves inside one shadow root raise no event here, so the control is known only when focus leaves the root.
        if (!closest.call(event.target, '.quasar-toast')) {
            remember(event.composedPath()[0]);
        }

        // Focus that moves on to another element is handled by focusin. The same event comes when the window loses focus,
        // and then the active element stays.
        if (event.relatedTarget) {
            return;
        }

        // An element that is removed did not lose focus to the user. The microtask runs after the removal is complete.
        if (movedByUser) {
            const target = event.target;
            queueMicrotask(() => {
                if (isConnected.call(target) && !hasFocus()) {
                    hold(null);
                }
            });
        }

        // Focus can be on its way into a frame, which is the active element only after the event.
        setTimeout(followUp);
    }, true);

    // Listens on the dialog, because the event does not leave a shadow root. It comes a moment after the dialog has closed,
    // and by then the dialog can be open again.
    function dialogClosed(event) {
        const dialog = event.currentTarget;
        followUp();
        if (isInClosedDialog(dialog)) {
            origins.delete(dialog);
        }
    }

    // Focus that moves into a frame raises no focusin here: the window loses focus and the frame becomes the active element,
    // in Firefox only after the event. When a dialog closes while a frame in it has focus, Chromium moves focus from the
    // page back into that frame, although nobody can see it any more.
    window.addEventListener('blur', () => setTimeout(() => {
        const active = innerActive();
        if (active instanceof HTMLIFrameElement && isInClosedDialog(active)) {
            restore();
        } else {
            noteFrame();
        }
    }));

    // The page does not see a press inside a frame, so a frame counts as the choice of the user. In a dialog the frame can
    // have got focus as the dialog opened.
    function noteFrame() {
        const active = innerActive();
        if (active instanceof HTMLIFrameElement) {
            moveTo(activeElement.call(document), active, !around(active, 'dialog'));
        }

        return active instanceof HTMLIFrameElement;
    }

    // Focus that moves from one frame to another raises no event here. After a click the frame is still the active element
    // and is noted now. The same move by keyboard or script stays unseen, and focus then returns to the first frame. No event
    // tells that focus leaves a frame, or that the user leaves a toast that has lost focus already, because its button is
    // disabled. If focus moves on to an element, focusin follows. The Tab key below can leave such a toast as well.
    page.addEventListener('pointerdown', (event) => {
        lastInputWasTouch = event.pointerType === 'touch' || event.pointerType === 'pen';
        movedByUser = true;
        useControl();
        if (noteFrame() || !hasFocus()) {
            hold(null);
        }
    }, true);

    // What a click does to focus after this is the work of a script, if the click was on the toast or in the dialog.
    window.addEventListener('click', (event) => {
        if (event.isTrusted) {
            movedByUser = !event.composedPath().includes(holder);
        }
    }, true);

    // The user goes on with a control to which a script moved focus.
    function useControl() {
        if (holder !== null && !isToast(holder) && !matches.call(holder, 'dialog')) {
            origins.delete(holder);
            hold(null);
        }
    }

    // Whoever uses the keyboard gets the text field back. The key that closed the toast can still be held, and its repeats
    // must not press the control that gets focus back. On the window, so that no other handler gets them first. Events made
    // by a script press nothing.
    window.addEventListener('keydown', (event) => {
        if (!event.isTrusted) {
            return;
        }

        lastInputWasTouch = false;
        movedByUser = event.key === 'Tab';
        if (movedByUser && !hasFocus()) {
            hold(null);
        }

        if (event.repeat) {
            ignoreHeldKey(event);
            return;
        }

        ignoredKeys.delete(event.key);
        useControl();
    }, true);

    // A handler can remove the toast as the key goes down. The keypress of the same key comes after that.
    window.addEventListener('keypress', ignoreHeldKey, true);

    function ignoreHeldKey(event) {
        if (event.isTrusted && ignoredKeys.has(event.key)) {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
    }

    // The browser refuses focus for a disabled, inert or hidden element, so the next one is tried. An element can also hand
    // focus on, so what counts is that something has it.
    function restore() {
        for (const path of outside.map(readAgain)) {
            for (const [index, reference] of path.entries()) {
                const element = reference.deref();
                if (!element || !isConnected.call(element)) {
                    continue;
                }

                // A table with cell navigation hands focus on to its active cell and scrolls there. So the cell goes first,
                // and when the cell must be skipped, the table is skipped too.
                const cell = activeCellOf(element);
                const target = cell ?? element;
                if (around(target, '[aria-hidden="true"]') || lastInputWasTouch && canOpenKeyboard(target, index === 0)) {
                    continue;
                }

                if (cell && takesFocus(cell) || takesFocus(element)) {
                    // Until they are pressed again.
                    ignoredKeys.add('Enter').add(' ');
                    return;
                }
            }
        }
    }

    // A row can hold another table with an active cell of its own.
    function activeCellOf(element) {
        return matches.call(element, '[data-quasar-cellnav]')
            ? [...querySelectorAll.call(element, '[data-quasar-cell-active]')]
                .find((cell) => closest.call(cell, '[data-quasar-cellnav]') === element)
            : undefined;
    }

    function takesFocus(element) {
        // A component can have a focus method of its own, and that one can fail.
        try {
            const focus = element instanceof HTMLFormElement ? HTMLElement.prototype.focus : element.focus;
            focus?.call(element, { preventScroll: true });
        } catch (error) {
            // Not every browser has it, and then an element with this name would be found instead.
            if (typeof window.reportError === 'function') {
                window.reportError(error);
            }
        }

        return hasFocus();
    }

    // A shadow host can give focus to a text field inside it. A closed shadow root cannot be seen from here, so a custom
    // element without a visible one counts as well, and so does an element that had focus although it cannot take it itself.
    function canOpenKeyboard(element, hadFocus) {
        const root = shadowRoot.call(element);
        return matches.call(element, opensKeyboard) || element instanceof HTMLElement && isContentEditable.call(element)
            || (root ? root.delegatesFocus
                : localName.call(element).includes('-') || hadFocus && matches.call(element, shadowHosts));
    }
})();
})();
