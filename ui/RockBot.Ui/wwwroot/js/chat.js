// Ported from MarimerLLC/rockbot src/RockBot.UserProxy.Blazor/wwwroot/js/chat.js at ff6c5cc.
// The theme is already on the body: an inline script at the top of App.razor's <body> applies
// the saved choice (rockbot.theme) or the system's colour scheme before the page is painted.

// ── Transcript snapshot ───────────────────────────────────────────────────
// What the chat looked like when this browser last showed it, so a reload (a phone waking the
// tab, a dropped circuit, a new pod) opens on that transcript, where the reader left it, instead
// of on a page that starts at the top and then scrolls. The live transcript replaces it once the
// page has caught up with the server (chatHelpers.endRestore, from Chat.razor).
//
// The snapshot is shown in .chat-snapshot, an element Blazor renders with no children of its own,
// so filling it never disturbs Blazor's diffing. The live .chat-messages is hidden meanwhile.
// It is kept in localStorage, so it outlives the tab; it is cleared on sign-out and on any page
// that is not the chat (the sign-in page after an expired session, access denied).
window.rbSnapshot = (function () {
    const KEY = 'rockbot.chatSnapshot';
    const VERSION = 1;
    // localStorage holds about 5 MB of UTF-16 per origin; leave the rest of it alone. A longer
    // transcript keeps its most recent messages.
    const MAX_CHARS = 1500000;
    // A backup save while the page is open; the one that matters is on leaving the tab.
    const SAVE_DELAY_MS = 10000;
    // Within this of the bottom, the reader counts as following the conversation.
    const PINNED_PX = 48;
    const RESTORING = 'rb-snapshot';
    const INTERACTIONS = ['wheel', 'touchmove', 'keydown', 'pointerdown'];
    // Markup that can run or load something; never put back from storage.
    const UNSAFE = 'script, iframe, object, embed, link, meta, style, base, frame, frameset';
    const idle = window.requestIdleCallback || function (f) { return setTimeout(f, 0); };

    let snapshotHtml = null; // shown while restoring
    let snapshotCount = 0;   // messages in the snapshot
    let restoring = false;   // the snapshot is on screen, the live transcript hidden
    let ended = false;       // endRestore has run: the live transcript is on screen
    let interacted = false;  // the reader has touched the page, so a scroll may be theirs
    let signedOut = false;
    // Until the live transcript has this many messages, don't save over the snapshot (the
    // history didn't load, so the live one is behind it).
    let holdSavesUntil = 0;
    // Where the transcript on screen should sit: { fromBottom: px } or { lastMessage: true }.
    let desired = null;
    let placedShell = null;  // the elements already positioned; only a new one is placed again
    let placedLive = null;
    let watched = null;      // the live .chat-messages being saved from
    let liveObserver = null;
    let saveTimer = null;

    function live() { return document.querySelector('.chat-messages:not(.chat-snapshot)'); }
    function shell() { return document.querySelector('.chat-snapshot'); }
    function onScreen() { return restoring ? shell() : live(); }

    // The transcript's messages, without the "Thinking" line (it comes and goes on its own).
    function messages(el) {
        return Array.prototype.filter.call(el.querySelectorAll('.message-wrapper'),
            function (m) { return !m.querySelector('.thinking-bubble'); });
    }

    function read() {
        try {
            const raw = window.localStorage.getItem(KEY);
            if (!raw) return null;
            const s = JSON.parse(raw);
            return s && s.v === VERSION && typeof s.html === 'string' && s.html.trim() ? s : null;
        } catch (e) {
            return null;
        }
    }

    function clear() {
        try { window.localStorage.removeItem(KEY); } catch (e) { /* nothing to clear */ }
    }

    // Puts the stored transcript into the snapshot element. Storage is not trusted: anything that
    // could run is dropped (a template parses without running or loading anything). The copy's
    // controls have no handlers behind them, so they are disabled, and a form in it (an MCP
    // question) must not submit natively and reload the page.
    function fill(s) {
        const t = document.createElement('template');
        t.innerHTML = snapshotHtml;
        t.content.querySelectorAll(UNSAFE).forEach(function (n) { n.remove(); });
        t.content.querySelectorAll('*').forEach(function (n) {
            for (const a of Array.from(n.attributes)) {
                const name = a.name.toLowerCase();
                const url = /^(href|src|action|formaction|xlink:href|srcdoc)$/.test(name);
                if (name.startsWith('on') || name === 'srcdoc'
                    || (url && /^\s*(javascript|data|vbscript):/i.test(a.value) && !/^\s*data:image\//i.test(a.value)))
                    n.removeAttribute(a.name);
            }
        });
        t.content.querySelectorAll('input, textarea, select, button').forEach(function (c) { c.disabled = true; });
        s.replaceChildren(t.content);
        s.addEventListener('submit', function (e) { e.preventDefault(); }, true);
    }

    // Sets a scroll position without the smooth animation .chat-messages has in CSS.
    function jumpTo(el, top) {
        const previous = el.style.scrollBehavior;
        el.style.scrollBehavior = 'auto';
        el.scrollTop = top;
        el.style.scrollBehavior = previous;
    }

    function fromBottom(el) {
        return Math.max(0, el.scrollHeight - el.clientHeight - el.scrollTop);
    }

    // The top of a message: where Chat.razor scrolls a new message to.
    function messageTop(el, m) {
        return m.getBoundingClientRect().top - el.getBoundingClientRect().top + el.scrollTop;
    }

    function place(el) {
        if (!el || !desired) return;
        if (desired.lastMessage) {
            const msgs = el.querySelectorAll('.message-wrapper');
            jumpTo(el, msgs.length ? messageTop(el, msgs[msgs.length - 1]) : el.scrollHeight);
        } else {
            jumpTo(el, el.scrollHeight - el.clientHeight - desired.fromBottom);
        }
    }

    function noteInteraction() { interacted = true; }

    // Follows the transcript on screen. Before the restore ends, only once the reader has touched
    // the page: until then the only scrolling is ours. Scroll events don't bubble; capture does.
    function onScroll(e) {
        if ((ended || interacted) && e.target === onScreen())
            desired = { fromBottom: fromBottom(e.target) };
    }

    // Blazor's first interactive render replaces the prerendered page with new elements (and a
    // resumed circuit can do it again later): an empty .chat-snapshot and a .chat-messages
    // scrolled to the top. Mutation callbacks run before the next paint, so putting both back
    // here means neither is ever seen. Only a new element is placed: re-placing on every change
    // would fight the reader's own scrolling.
    function onPageMutation() {
        if (restoring) {
            const s = shell();
            if (s && s !== placedShell) {
                fill(s);
                place(s);
                placedShell = s;
            }
        } else {
            const el = live();
            if (!el || el === placedLive) return;
            place(el);
            placedLive = el;
            if (ended) watchLive(el);
        }
    }

    function capture(el) {
        let html = el.innerHTML;
        if (html.length > MAX_CHARS) {
            html = '';
            for (let node = el.lastElementChild; node; node = node.previousElementSibling) {
                const part = node.outerHTML;
                if (html.length + part.length > MAX_CHARS) break;
                html = part + html;
            }
        }
        return { v: VERSION, html: html, fromBottom: fromBottom(el), savedAt: Date.now() };
    }

    function save() {
        clearTimeout(saveTimer);
        saveTimer = null;
        // Before the restore ends the live transcript may not have caught up yet: keep the old one.
        if (signedOut || !ended) return;
        const el = live();
        if (!el) return;
        if (holdSavesUntil > 0) {
            if (messages(el).length < holdSavesUntil) return;
            holdSavesUntil = 0;
        }
        try {
            window.localStorage.setItem(KEY, JSON.stringify(capture(el)));
        } catch (e) {
            // Full or blocked: drop the old one rather than restore something stale next time.
            clear();
        }
    }

    function saveSoon() {
        if (saveTimer === null) saveTimer = setTimeout(function () { idle(save); }, SAVE_DELAY_MS);
    }

    // After the restore: keep the snapshot current with the live transcript and its position.
    function watchLive(el) {
        if (liveObserver) liveObserver.disconnect();
        watched = el;
        liveObserver = new MutationObserver(saveSoon);
        liveObserver.observe(el, { childList: true, subtree: true, characterData: true, attributes: true });
        el.addEventListener('scroll', saveSoon, { passive: true });
    }

    function start() {
        if (!live()) {
            // Not the chat page: signed out, an expired session's sign-in page, access denied.
            clear();
            return;
        }

        const snapshot = read();
        restoring = !!snapshot && !!shell();
        if (restoring) {
            snapshotHtml = snapshot.html;
            const s = shell();
            fill(s);
            snapshotCount = messages(s).length;
            document.body.classList.add(RESTORING);
            desired = { fromBottom: snapshot.fromBottom || 0 };
            place(s);
            placedShell = s;
        } else {
            desired = { lastMessage: true };
            placedLive = live();
            place(placedLive);
        }

        for (const type of INTERACTIONS)
            document.addEventListener(type, noteInteraction, { passive: true, capture: true });
        document.addEventListener('scroll', onScroll, { passive: true, capture: true });
        new MutationObserver(onPageMutation).observe(document.body, { childList: true, subtree: true });

        // Leaving the tab (switching apps on a phone included) is the moment worth keeping.
        document.addEventListener('visibilitychange', function () {
            if (document.visibilityState === 'hidden') save();
        });
        window.addEventListener('pagehide', save);

        // Signing out takes the transcript off this device.
        document.addEventListener('submit', function (e) {
            const action = e.target && e.target.getAttribute && e.target.getAttribute('action');
            if (action === '/auth/logout') {
                signedOut = true;
                clear();
                // The per-user transcript cache, saved responses and open thread go with it —
                // every user's keys, not only the registered one's: chatHelpers exists by the
                // time a form can be submitted.
                if (window.chatHelpers) {
                    if (window.chatHelpers.clearTranscriptCache)
                        window.chatHelpers.clearTranscriptCache();
                    if (window.chatHelpers.clearSavedResponses)
                        window.chatHelpers.clearSavedResponses();
                    if (window.chatHelpers.clearOpenThread)
                        window.chatHelpers.clearOpenThread();
                }
            }
        }, true);
    }

    // The live transcript is ready: show it, where the reader was in the snapshot (or at the last
    // message), and keep the snapshot current from now on. caughtUp is false when the history
    // didn't load: the live transcript may then be behind the snapshot, which is kept until the
    // live one has as many messages. With onlyIfComplete, a live transcript shorter than the
    // snapshot doesn't end the restore yet. Returns whether the restore is over.
    function endRestore(caughtUp, onlyIfComplete) {
        const el = live();
        if (ended || !el) return true;
        if (onlyIfComplete && restoring && messages(el).length < snapshotCount) return false;
        ended = true;
        for (const type of INTERACTIONS)
            document.removeEventListener(type, noteInteraction, { capture: true });

        let top = null;
        if (restoring) {
            // Where the reader had the snapshot, read while it is still laid out.
            const s = shell();
            const wasPinned = !s || fromBottom(s) <= PINNED_PX;
            const shellTop = s ? s.scrollTop : 0;
            restoring = false;
            document.body.classList.remove(RESTORING);
            if (!caughtUp) holdSavesUntil = snapshotCount;

            // What came in while the page was away goes below what the snapshot had. A reader who
            // was following along starts at the first new message, read top to bottom, as
            // Chat.razor does for one that arrives live; anyone else stays where they were.
            const msgs = messages(el);
            if (msgs.length > snapshotCount)
                top = wasPinned ? messageTop(el, msgs[snapshotCount]) : shellTop;
            if (s) s.replaceChildren();
        }
        snapshotHtml = null;
        if (top !== null) jumpTo(el, top);
        else place(el);
        placedLive = el;
        watchLive(el);
        save();
        return true;
    }

    return { start: start, endRestore: endRestore };
})();

window.rbSnapshot.start();

// The feed's place in this browser (the plain client's feedLast / feedRead): the last
// notification id seen and the last one read. Storage can be unavailable (private windows,
// blocked site data): reading then gives 0, as a fresh browser's does.
function readFeedId(key) {
    try {
        const n = Number(window.localStorage.getItem(key));
        return Number.isFinite(n) && n > 0 ? n : 0;
    } catch (e) {
        return 0;
    }
}

function writeFeedId(key, id) {
    try {
        window.localStorage.setItem(key, String(id));
    } catch (e) {
        // Not remembered; the feed still works for this page.
    }
}

// The user this browser's transcript cache and saved responses (UI.5b) are keyed by: the
// signed-in user's email, or "anonymous" while the page hasn't registered one yet (the
// circuit's first render — or while auth is off). Keyed per user so a different user on this
// browser never sees them; the page registers it before it reads or writes the storage, and
// sign-out clears every user's keys.
let storageUser = 'anonymous';

function storageKey(prefix, user) {
    return 'rockbot.' + prefix + '.' + (user || storageUser);
}

// A stored list for the page to read as a stream (Chat.razor's ReadStorageAsync): returned as a
// string, one over the circuit's message limit would close the connection. Empty when absent.
function storedBytes(json) {
    return new TextEncoder().encode(json || '');
}

// Removes every key a prefix carries — every user's, not only the registered one's: sign-out
// takes the browser's copies of all of them, and the page may have registered a different user
// than the one who last used this browser.
function clearStorageKeys(prefix, storage) {
    try {
        storage = storage || window.localStorage;
        const full = 'rockbot.' + prefix + '.';
        const keys = [];
        for (let i = 0; i < storage.length; i++) {
            const key = storage.key(i);
            if (key !== null && key.startsWith(full))
                keys.push(key);
        }
        for (const key of keys)
            storage.removeItem(key);
    } catch (e) {
        // Nothing to clear.
    }
}

window.chatHelpers = {
    // The user the per-user storage keys are for (UI.5b): the page registers it on the
    // circuit's first render. The page passes it to the reads and writes below as well;
    // sign-out's cleanup uses the registered one.
    setStorageUser: function (user) {
        storageUser = (typeof user === 'string' && user) ? user : 'anonymous';
    },
    setPageTitle: function (title) {
        document.title = title;
    },

    getFeedLast: function () {
        return readFeedId('rockbot.feedLast');
    },

    setFeedLast: function (id) {
        writeFeedId('rockbot.feedLast', id);
    },

    isVisible: function () {
        return document.visibilityState === 'visible';
    },

    getFeedRead: function () {
        return readFeedId('rockbot.feedRead');
    },

    setFeedRead: function (id) {
        writeFeedId('rockbot.feedRead', id);
    },

    // The last workspace folder the Files panel (UI.5a) listed successfully, as the plain
    // client's filesPath does: the panel opens there. Storage can be unavailable (private
    // windows, blocked site data): reading then gives the workspace root, and the folder
    // lasts the page only.
    getFilesPath: function () {
        try {
            return window.localStorage.getItem('rockbot.filesPath') || '.';
        } catch (e) {
            return '.';
        }
    },

    setFilesPath: function (path) {
        try {
            window.localStorage.setItem('rockbot.filesPath', path);
        } catch (e) {
            // Not remembered; the folder still lists for this page.
        }
    },

    clearFilesPath: function () {
        try {
            window.localStorage.removeItem('rockbot.filesPath');
        } catch (e) {
            // Nothing to clear.
        }
    },

    // The transcript cache (UI.5b): the last transcript this browser showed for each thread, as
    // JSON the page writes and reads under the user's key, so a page open or a thread switch
    // shows it at once until the Host's history arrives. Storage can be unavailable (private
    // windows, blocked site data): reading then gives nothing, and the page simply waits for the
    // Host. Cleared on sign-out.
    getTranscriptCache: function (user) {
        try {
            return storedBytes(window.localStorage.getItem(storageKey('transcriptCache', user)));
        } catch (e) {
            return storedBytes(null);
        }
    },

    setTranscriptCache: function (user, json) {
        try {
            window.localStorage.setItem(storageKey('transcriptCache', user), json);
        } catch (e) {
            // Not remembered; the page still shows the Host's history.
        }
    },

    clearTranscriptCache: function () {
        clearStorageKeys('transcriptCache');
    },

    // The thread this browser last had open (the plain client's store.get("thread")): the chat page
    // reopens it while the Host still carries it, else the newest user thread. Keyed per user like
    // the transcript cache and the saved responses; storage can be unavailable, and reading then
    // gives nothing. Cleared on sign-out.
    getOpenThread: function (user) {
        try {
            return window.localStorage.getItem(storageKey('openThread', user));
        } catch (e) {
            return null;
        }
    },

    // The side topic this tab has open: a reload stays in it, a new tab opens Main.
    getTabThread: function (user) {
        try {
            return window.sessionStorage.getItem(storageKey('tabThread', user));
        } catch (e) {
            return null;
        }
    },

    setOpenThread: function (user, threadId, isMain) {
        try {
            window.sessionStorage.setItem(storageKey('tabThread', user), isMain ? '' : threadId);
        } catch (e) {
            // Not remembered; a reload opens Main.
        }
        try {
            window.localStorage.setItem(storageKey('openThread', user), threadId);
        } catch (e) {
            // Not remembered; the page still opens, on the newest user thread next time.
        }
    },

    clearOpenThread: function () {
        clearStorageKeys('openThread');
        try {
            clearStorageKeys('tabThread', window.sessionStorage);
        } catch (e) {
            // Blocked storage held nothing.
        }
    },

    // The saved responses an earlier version kept in this browser (UI.5b), as JSON under the
    // user's key. The Host keeps them now: the page sends it these and writes back only the ones
    // it didn't take, null when none are left. Storage can be unavailable, and reading then gives
    // nothing. Cleared on sign-out.
    getSavedResponses: function (user) {
        try {
            return storedBytes(window.localStorage.getItem(storageKey('savedResponses', user)));
        } catch (e) {
            return storedBytes(null);
        }
    },

    setSavedResponses: function (user, json) {
        try {
            if (json === null)
                window.localStorage.removeItem(storageKey('savedResponses', user));
            else
                window.localStorage.setItem(storageKey('savedResponses', user), json);
        } catch (e) {
            // Unchanged: the page sends them all again, which the Host takes as already saved.
        }
    },

    clearSavedResponses: function () {
        clearStorageKeys('savedResponses');
    },

    endRestore: function (caughtUp, onlyIfComplete) {
        return window.rbSnapshot.endRestore(!!caughtUp, !!onlyIfComplete);
    },

    isDarkMode: function () {
        return document.body.classList.contains('dark-mode');
    },

    // The light / dark choice, remembered per browser (read back by App.razor's inline script).
    setDarkMode: function (dark) {
        document.body.classList.toggle('dark-mode', !!dark);
        try {
            window.localStorage.setItem('rockbot.theme', dark ? 'dark' : 'light');
        } catch (e) {
            // Not remembered; the page still switches.
        }
    },

    // The Simple / Detailed view, remembered per browser. Detailed is the default: reading a
    // storage that holds no choice (or can't be read — private windows, blocked site data) gives
    // Detailed, and the choice lasts the page only.
    getDetailLevel: function () {
        try {
            return window.localStorage.getItem('rockbot.detailLevel') === 'simple' ? 'simple' : 'detailed';
        } catch (e) {
            return 'detailed';
        }
    },

    setDetailLevel: function (level) {
        try {
            window.localStorage.setItem('rockbot.detailLevel', level === 'detailed' ? 'detailed' : 'simple');
        } catch (e) {
            // Not remembered; the page still switches.
        }
    },

    // Moves focus to the first element matching a selector, when there is one.
    focusSelector: function (selector) {
        const el = document.querySelector(selector);
        if (el) el.focus();
    },

    // Brings a linked activity card into view and focus (#933, #949). The card's head is focused
    // when it is a working toggle. A card with nothing to expand (a wisp that finished within a
    // second) has a disabled head, which can't take focus, so the card itself is focused instead:
    // focusable only for that moment, so clicks inside cards never focus them.
    focusActivityCard: function (headId) {
        const head = document.getElementById(headId);
        if (!head) return;
        if (!head.disabled) {
            head.focus();
            return;
        }
        const card = head.closest('.activity-card');
        if (!card) return;
        card.setAttribute('tabindex', '-1');
        card.classList.add('activity-card-linked');
        card.addEventListener('blur', function () {
            card.removeAttribute('tabindex');
            card.classList.remove('activity-card-linked');
        }, { once: true });
        card.focus();
    },

    getBrowserTimezone: function () {
        try {
            return Intl.DateTimeFormat().resolvedOptions().timeZone;
        } catch (e) {
            return 'UTC';
        }
    },

    // Opens a URL in a new tab with no opener (the MCP sign-in link, UI.4b), as the plain
    // client's signIn does: the tab's opener is nulled so the new tab can't reach this one.
    // Returns whether the tab opened — a popup blocker can stop a window the script opens (the
    // sign-in link is known only after a server round trip, outside the click), and then the
    // page shows a link the user can click instead.
    openTab: function (url) {
        const tab = window.open(url, '_blank');
        if (tab) {
            try {
                tab.opener = null;
            } catch (e) {
                // Cross-origin already: nothing to null.
            }
        }
        return !!tab;
    },

    // v2: keeps the transcript at its end while it grows, unless the reader has scrolled up.
    followEnd: function (selector) {
        const el = document.querySelector(selector);
        if (!el || el._follow) return;
        el._follow = { pinned: true };
        el.addEventListener('scroll', function () {
            el._follow.pinned = el.scrollHeight - el.clientHeight - el.scrollTop < 80;
        }, { passive: true });
    },

    scrollToEnd: function (selector, force) {
        const el = document.querySelector(selector);
        if (!el || !(force || !el._follow || el._follow.pinned)) return;
        const previous = el.style.scrollBehavior;
        el.style.scrollBehavior = 'auto';
        el.scrollTop = el.scrollHeight;
        el.style.scrollBehavior = previous;
        if (el._follow) el._follow.pinned = true;
    },

    // Older messages are about to appear above: what the reader is looking at stays where it is.
    // One change of the transcript, before it is painted.
    keepPlace: function (selector) {
        const el = document.querySelector(selector);
        if (!el) return;
        const fromEnd = el.scrollHeight - el.scrollTop;
        if (el._follow) el._follow.pinned = false;
        const observer = new MutationObserver(function () {
            observer.disconnect();
            const previous = el.style.scrollBehavior;
            el.style.scrollBehavior = 'auto';
            el.scrollTop = el.scrollHeight - fromEnd;
            el.style.scrollBehavior = previous;
        });
        observer.observe(el, { childList: true });
        // The page can turn out to change nothing here: a later message must not move the reader.
        setTimeout(function () { observer.disconnect(); }, 2000);
    },

    preventEnterNewline: function (element) {
        element.addEventListener('keydown', function (e) {
            if (e.key === 'Enter' && !e.shiftKey && !e.ctrlKey) {
                // Plain Enter — prevent default so the form doesn't add a newline;
                // Blazor's HandleKeyDown will call SendMessage.
                e.preventDefault();
            }
            // Shift+Enter and Ctrl+Enter: allow default so the browser inserts a newline.
        });
    },

    initInputHistory: function (element) {
        element._inputHistory = [];
        element._historyIndex = -1;
        element._draft = '';

        element.addEventListener('keydown', function (e) {
            if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;

            const history = element._inputHistory;
            if (history.length === 0 && e.key === 'ArrowUp') return;

            const value = element.value;
            const selStart = element.selectionStart;
            const selEnd = element.selectionEnd;

            if (e.key === 'ArrowUp') {
                // Only navigate if cursor is on the first line (no newline before it)
                if (value.substring(0, selStart).includes('\n')) return;

                e.preventDefault();
                if (element._historyIndex === -1) {
                    element._draft = value;
                    element._historyIndex = history.length - 1;
                } else if (element._historyIndex > 0) {
                    element._historyIndex--;
                }
                element.value = history[element._historyIndex];

            } else { // ArrowDown
                if (element._historyIndex === -1) return;
                // Only navigate if cursor is on the last line (no newline after it)
                if (value.substring(selEnd).includes('\n')) return;

                e.preventDefault();
                if (element._historyIndex < history.length - 1) {
                    element._historyIndex++;
                    element.value = history[element._historyIndex];
                } else {
                    // Past the end — restore the draft
                    element._historyIndex = -1;
                    element.value = element._draft;
                }
            }

            element.selectionStart = element.selectionEnd = element.value.length;
            // Notify Blazor's @bind so currentMessage stays in sync
            element.dispatchEvent(new Event('input', { bubbles: true }));
        });
    },

    addToHistory: function (element, text) {
        if (!text || !text.trim()) return;
        const trimmed = text.trim();
        const history = element._inputHistory || (element._inputHistory = []);
        // Skip consecutive duplicates
        if (history.length === 0 || history[history.length - 1] !== trimmed) {
            history.push(trimmed);
        }
        element._historyIndex = -1;
        element._draft = '';
    },

    // The More menu (UI.5a): the arrow keys move between the items on screen (a narrow header's
    // menu shows more of them), wrapping, and must not scroll the page; and focus leaving the menu
    // closes it, through Chat.razor's close — which keeps it shut when the menu was already
    // closed, so Tabbing past the More button on its own doesn't pull focus back.
    watchMoreMenu: function (menu, closer) {
        menu.addEventListener('keydown', function (e) {
            if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
            if (e.target.tagName === 'SELECT') return; // the model picker's own keys
            e.preventDefault();
            const items = chatHelpers.menuItems(menu);
            if (items.length === 0) return; // closed: Chat.razor opens it
            const at = items.indexOf(document.activeElement);
            const step = e.key === 'ArrowDown' ? 1 : -1;
            const next = at < 0 ? (step > 0 ? 0 : items.length - 1) : (at + step + items.length) % items.length;
            items[next].focus();
        });
        menu.addEventListener('focusout', function (e) {
            // The window losing focus (a phone's picker for the model does that) leaves the
            // active element where it was: focus hasn't left the menu.
            if (menu.contains(document.activeElement)) return;
            if (!e.relatedTarget || !menu.contains(e.relatedTarget))
                closer.invokeMethodAsync('CloseMoreMenu').catch(function () { });
        });
    },

    // The menu's items that this width shows and that can take focus.
    menuItems: function (menu) {
        return Array.prototype.filter.call(menu.querySelectorAll('[role^="menuitem"]'),
            function (item) { return !item.disabled && item.getClientRects().length > 0; });
    },

    focusFirstMenuItem: function (menu) {
        const items = chatHelpers.menuItems(menu);
        if (items.length > 0) items[0].focus();
    },

    // Focuses the first of these elements that is on screen: a header button, or the menu button
    // that stands in for it on a narrow screen.
    focusFirstVisible: function (...elements) {
        const el = elements.find(function (e) { return e && e.getClientRects().length > 0; });
        if (el) el.focus();
    },

    focusInputOnWindowFocus: function (element) {
        const focusable = 'input, textarea, button, select, a[href], [tabindex]:not([tabindex="-1"])';
        let activatedByInteractiveClick = false;
        let reclaimActive = false;
        let reclaimTimer = null;

        // When the window loses focus, cancel any pending reclaim guard.
        window.addEventListener('blur', function () {
            activatedByInteractiveClick = false;
            reclaimActive = false;
            clearTimeout(reclaimTimer);
        });

        // pointerdown fires before window.focus, so we know whether the click
        // that is about to activate the window targeted an interactive element.
        document.addEventListener('pointerdown', function (e) {
            activatedByInteractiveClick = !!e.target.closest(focusable);
        });

        // When the window gains focus, auto-focus the textarea unless:
        //   • the user clicked an interactive element (let the browser handle focus), or
        //   • the textarea is disabled (message is being processed).
        window.addEventListener('focus', function () {
            if (!activatedByInteractiveClick && !element.disabled) {
                // Arm the reclaim guard: for the next 500 ms, if focus leaves
                // the textarea to body/null we'll immediately pull it back.
                // This handles both the initial browser focus-reset and any
                // subsequent Blazor render-cycle focus disruptions.
                reclaimActive = true;
                clearTimeout(reclaimTimer);
                reclaimTimer = setTimeout(function () { reclaimActive = false; }, 500);

                // Also do an immediate deferred focus so the textarea is set
                // right after the browser finishes processing the activating click.
                setTimeout(function () {
                    const active = document.activeElement;
                    const onBody = !active || active === document.body || active === document.documentElement;
                    if (onBody && !element.disabled) {
                        element.focus();
                    }
                }, 0);
            }
            activatedByInteractiveClick = false; // reset for next activation
        });

        // Reclaim guard: while reclaimActive, if focus drifts from the textarea
        // to body/null (browser reset or Blazor render), pull it back immediately.
        // We allow focus to leave for real interactive targets (buttons, links, etc.).
        element.addEventListener('focusout', function (e) {
            if (!reclaimActive || element.disabled || !document.hasFocus()) return;
            const to = e.relatedTarget;
            // Genuine interactive target — let it go.
            if (to && to !== document.body && to !== document.documentElement) return;
            // Focus went to body/null — reclaim on next animation frame so the
            // browser has finished its own focus bookkeeping.
            requestAnimationFrame(function () {
                if (reclaimActive && !element.disabled && document.hasFocus() &&
                    (!document.activeElement ||
                     document.activeElement === document.body ||
                     document.activeElement === document.documentElement)) {
                    element.focus();
                }
            });
        });
    }
};
