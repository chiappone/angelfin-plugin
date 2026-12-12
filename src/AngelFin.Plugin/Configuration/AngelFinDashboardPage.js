// AngelFin Dashboard + Generate Filters — in-shell plugin configuration-page
// behavior. Both fragments (Configuration/AngelFinDashboardPage.html and
// Configuration/AngelFinGeneratePage.html) carry the same
// data-controller="__plugin/angelfindashboardjs" and share this module
// (registered in Plugin.cs GetPages() as the "AngelFinDashboardjs" page).
//
// The cards themselves are LIVE SERVER-RENDERED state (filters, bindings,
// preferences, generation queue, community, activity) built by the plugin's
// MVC surface (GET /AngelFin and GET /AngelFin/generate). Inline scripts
// never execute inside the Jellyfin shell (config pages are injected into the
// DOM via innerHTML), so this module fetches that same-origin HTML, strips its
// <script> blocks, injects the topbar pills + cards into the fragment, and
// wires every behavior here: search picker, Generate, queue polling, and the
// plugin form posts (bindings accept/reject, prefs/save, community
// fetch/publish/report) — kept in-shell instead of navigating away.

const AF_SOURCES = {
    dashboard: { url: '/AngelFin', topbarTarget: 'afDashTopbar', contentTarget: 'afDashContent' },
    generate: { url: '/AngelFin/generate', topbarTarget: 'afGenTopbar', contentTarget: 'afGenContent' }
};

// Generation jobs checkpoint to jobs.json asynchronously — poll the queue.
const AF_QUEUE_POLL_MS = 15000;

export default function (view, params) {
    let activeSource = null;
    let pollTimer = null;

    function el(id) { return view.querySelector('#' + id); }

    function fetchDoc(url) {
        return window.fetch(url, { headers: { 'Accept': 'text/html' } })
            .then(function (res) {
                if (!res.ok) throw new Error('HTTP ' + res.status);
                return res.text();
            })
            .then(function (text) {
                const doc = new DOMParser().parseFromString(text, 'text/html');
                // Scripts injected via innerHTML never execute — strip them;
                // their behaviors live in this module.
                doc.querySelectorAll('script').forEach(function (s) { s.remove(); });
                return doc;
            });
    }

    function cardList(root) {
        if (!root) return [];
        return Array.prototype.slice.call(root.querySelectorAll('.card'));
    }

    function generationCardOf(cards) {
        for (let i = 0; i < cards.length; i++) {
            const h2 = cards[i].querySelector('.card-hd h2');
            if (h2 && h2.textContent.indexOf('Generation') !== -1) return cards[i];
        }
        return null;
    }

    function showNote(container, msg) {
        if (!container) return;
        let note = container.querySelector('.af-dash-note');
        if (!note) {
            note = document.createElement('p');
            note.className = 'af-dash-note';
            container.insertBefore(note, container.firstChild);
        }
        note.textContent = msg;
    }

    function clearNote(container) {
        const note = container && container.querySelector('.af-dash-note');
        if (note) note.remove();
    }

    function stopPolling() {
        if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
        activeSource = null;
    }

    // Queue polling refreshes ONLY the generation card's queue part so an
    // in-flight search / results in the picker survive the refresh.
    function refreshQueue() {
        const source = activeSource;
        if (!source) { stopPolling(); return; }
        const content = el(source.contentTarget);
        if (!content || !document.body.contains(content)) { stopPolling(); return; }
        fetchDoc(source.url).then(function (doc) {
            if (!activeSource || !document.body.contains(content)) { stopPolling(); return; }
            const liveCard = generationCardOf(cardList(content));
            const freshCard = generationCardOf(cardList(doc.querySelector('.content')));
            if (!liveCard || !freshCard) return;
            const liveBody = liveCard.querySelector('.card-bd');
            const freshBody = freshCard.querySelector('.card-bd');
            if (!liveBody || !freshBody) return;
            const liveResults = liveBody.querySelector('#gen-search-results');
            const freshResults = freshBody.querySelector('#gen-search-results');
            if (!liveResults || !freshResults) {
                // No picker in the fresh render (e.g. generation not
                // configured): replace the body wholesale.
                liveBody.parentNode.replaceChild(freshBody.cloneNode(true), liveBody);
                return;
            }
            const liveCount = liveCard.querySelector('.card-hd .count');
            const freshCount = freshCard.querySelector('.card-hd .count');
            if (liveCount && freshCount) liveCount.textContent = freshCount.textContent;
            // Replace everything after the picker (queue table, notes) with the
            // fresh render; keep the live picker and its search results.
            while (liveResults.nextSibling) liveBody.removeChild(liveResults.nextSibling);
            let n = freshResults.nextSibling;
            while (n) {
                liveBody.appendChild(n.cloneNode(true));
                n = n.nextSibling;
            }
        }).catch(function () { /* transient — the next tick retries */ });
    }

    function startPolling(source) {
        stopPolling();
        activeSource = source;
        pollTimer = setInterval(refreshQueue, AF_QUEUE_POLL_MS);
    }

    // ---- Generation movie picker (ported from the /AngelFin inline script) ----
    function bindPicker(scope) {
        const input = scope.querySelector('#gen-search-input');
        const btn = scope.querySelector('#gen-search-btn');
        const statusEl = scope.querySelector('#gen-search-status');
        const results = scope.querySelector('#gen-search-results');
        if (!input || !btn || !statusEl || !results) return; // fragment without the picker

        function esc(s) {
            const d = document.createElement('div');
            d.textContent = s === null || s === undefined ? '' : String(s);
            return d.innerHTML;
        }

        function pill(label, cls) {
            return "<span class='status-pill " + cls + "'><span class='dot'></span>" + esc(label) + "</span>";
        }

        function jobCell(job) {
            if (!job) { return "<span class='muted'>no job</span>"; }
            const cls = { completed: 'ok', running: 'ok', queued: 'warn', cancelled: 'err', failed: 'err' }[job.status] || 'warn';
            return pill(job.status, cls);
        }

        function render(items) {
            if (!items.length) {
                results.innerHTML = "<p class='muted'>No movies matched.</p>";
                return;
            }
            let html = "<table><tr><th>Title</th><th>Year</th><th>Filter</th><th>Latest job</th><th></th></tr>";
            items.forEach(function (it) {
                html += "<tr><td>" + esc(it.name) + "</td><td class='mono'>" + esc(it.year === null || it.year === undefined ? '-' : it.year) + "</td>"
                    + "<td>" + (it.hasFilter ? pill('filter loaded', 'ok') : "<span class='muted'>no filter</span>") + "</td>"
                    + "<td>" + jobCell(it.job) + "</td>"
                    + "<td><button class='btn btn-p gen-generate' type='button' data-item-id='" + esc(it.itemId) + "'>Generate</button></td></tr>";
            });
            results.innerHTML = html + "</table>";
            Array.prototype.forEach.call(results.querySelectorAll('.gen-generate'), function (b) {
                b.addEventListener('click', function () { generate(b.getAttribute('data-item-id')); });
            });
        }

        function search() {
            statusEl.textContent = 'Searching…';
            window.fetch('/AngelFin/generation-search?limit=20&q=' + encodeURIComponent(input.value.trim()))
                .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
                .then(function (res) {
                    if (!res.ok) {
                        statusEl.textContent = (res.body && res.body.error) || 'Search failed.';
                        results.innerHTML = '';
                        return;
                    }
                    statusEl.textContent = '';
                    render(res.body.items || []);
                })
                .catch(function () { statusEl.textContent = 'Search failed.'; });
        }

        function generate(itemId) {
            statusEl.textContent = 'Queueing generation…';
            window.fetch('/AngelFin/generation-jobs', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ itemId: itemId })
            })
                .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
                .then(function (res) {
                    if (!res.ok) {
                        statusEl.textContent = (res.body && res.body.error) || 'Queueing failed.';
                        return;
                    }
                    if (res.body.created) {
                        statusEl.textContent = 'Generation job queued — refreshing…';
                        // In-shell refresh of the queue table (standalone page
                        // reloads here; that would exit the Jellyfin shell).
                        setTimeout(refreshQueue, 800);
                    } else {
                        statusEl.textContent = 'Already ' + (res.body.status || 'queued') + ' — duplicate request, nothing new queued.';
                    }
                })
                .catch(function () { statusEl.textContent = 'Queueing failed.'; });
        }

        btn.addEventListener('click', search);
        input.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') { e.preventDefault(); search(); }
        });
    }

    // Plugin form posts (bindings accept/reject, prefs/save, community
    // fetch/publish/report) submit via fetch and re-render in place so the
    // user never leaves the Jellyfin shell.
    function bindForms(scope, reload) {
        scope.addEventListener('submit', function (ev) {
            const form = ev.target;
            if (!form || form.tagName !== 'FORM') return;
            const action = form.getAttribute('action') || '';
            if (action.indexOf('/AngelFin/') !== 0) return;
            ev.preventDefault();
            clearNote(scope);
            window.fetch(action, { method: 'POST', body: new FormData(form) })
                .then(function (res) {
                    if (!res.ok) throw new Error('HTTP ' + res.status);
                    return res.text();
                })
                .then(function () { reload(); })
                .catch(function (err) {
                    showNote(scope, 'Request failed: ' + (err && err.message ? err.message : err));
                });
        });
    }

    function start(source) {
        const topbar = el(source.topbarTarget);
        const content = el(source.contentTarget);
        if (!topbar || !content) return false; // the other fragment is on screen
        let rendering = false;

        function render(doc) {
            const top = doc.querySelector('.topbar');
            const cards = cardList(doc.querySelector('.content'));
            if (top) {
                topbar.textContent = '';
                topbar.appendChild(top.cloneNode(true));
            }
            content.textContent = '';
            cards.forEach(function (c) { content.appendChild(c.cloneNode(true)); });
            clearNote(content);
            bindPicker(content);
            bindForms(content, load);
        }

        function load() {
            if (rendering || !document.body.contains(content)) return;
            rendering = true;
            fetchDoc(source.url)
                .then(render)
                .catch(function (err) {
                    content.textContent = '';
                    showNote(content, 'Failed to load the AngelFin dashboard content: '
                        + (err && err.message ? err.message : err));
                })
                .finally(function () { rendering = false; });
        }

        load();
        startPolling(source);
        return true;
    }

    view.addEventListener('viewshow', function () {
        // Both fragments share this controller module; exactly one of them is
        // present in the view — init whichever is.
        if (!start(AF_SOURCES.dashboard)) {
            start(AF_SOURCES.generate);
        }
    });

    view.addEventListener('viewhide', function () {
        stopPolling();
    });
}
