// AngelFin Settings — plugin configuration-page behavior module
// (data-controller="__plugin/angelfinsettingsjs", registered in Plugin.cs
// GetPages() as the "angelfinsettingsjs" page).
//
// The page hosts the plugin config form PLUS the former standalone Dashboard
// and Generate Filters menu items, merged in as the "Dashboard" and "Generate
// Filters" sections. The Dashboard section is further split into INNER TABS
// (overview / filters / browse / generation) — see AF_DASH_TABS; bindings, preferences
// and activity were removed from the dashboard (2026-12-14, user decision —
// per-user preferences live in the Users settings section).
// The cards are LIVE SERVER-RENDERED state (filters, generation queue) built
// by the plugin's MVC surface
// (GET /AngelFin and GET /AngelFin/generate). Inline scripts never execute
// inside the Jellyfin shell (config pages are injected into the DOM via
// innerHTML), so this module fetches that same-origin HTML, strips its
// <script> blocks, injects the status pills + cards into the tab containers,
// and wires every behavior here: search picker, Generate, queue polling, and
// the plugin form posts (community fetch/publish/report) — kept in-shell
// instead of navigating away.

const AngelFinSettingsConfig = { pluginUniqueId: 'b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10' };

// All plugin-platform /AngelFin/* requests must carry the Jellyfin
// Authorization header from the web client's existing signed-in session.
// Get it from the web client's own API client at request time; never put a
// token in a URL, page markup, console log, or plugin-owned storage.
function afAngelFinAuthHeader() {
    try {
        const api = window.ApiClient;
        if (api && typeof api.getAuthorizationHeader === 'function') {
            const header = api.getAuthorizationHeader();
            if (header && typeof header === 'string') return header;
        }
        if (api && typeof api.accessToken === 'function') {
            const token = api.accessToken();
            if (token) return 'MediaBrowser Token="' + token + '"';
        }
    } catch (e) { /* no session header available */ }
    return '';
}

const afNativeFetch = typeof window.fetch === 'function' ? window.fetch.bind(window) : null;

function afAngelFinFetch(url, options) {
    const opts = Object.assign({}, options || {});
    const headers = new Headers(opts.headers || {});
    const auth = afAngelFinAuthHeader();
    if (auth) headers.set('Authorization', auth);
    opts.headers = headers;
    return afNativeFetch ? afNativeFetch(url, opts) : Promise.reject(new Error('fetch unavailable'));
}

// Same-origin surfaces the merged Dashboard section renders from. The
// Dashboard section renders the /AngelFin cards into INNER TABS (lazy
// per-tab containers, see AF_DASH_TABS); the Generation tab renders the
// /AngelFin generation card (movie picker + job queue) from the same
// cached document.
const AF_GEN_URL = '/AngelFin/generate';

// Dashboard inner tabs: each /AngelFin card lands in its tab's container,
// lazy-loaded on first activation from ONE cached stripped document.
const AF_DASH_URL = '/AngelFin';
const AF_DASH_TABS = ['overview', 'filters', 'browse', 'generation', 'activity'];

function dashTabOfCard(card) {
    const h2 = card.querySelector('.card-hd h2');
    if (!h2) return null;
    const title = h2.textContent;
    if (title.indexOf('Filters') === 0) return 'filters';
    // The Browse Community card (registry search + paste install) is its
    // own "browse" tab (same cached /AngelFin document; install posts
    // reuse the community fetch flow).
    if (title.indexOf('Browse Community') === 0) return 'browse';
    // The Generation card (movie picker + job queue) is its own tab.
    if (title.indexOf('Generation') === 0) return 'generation';
    return null;
}

// Generation jobs checkpoint to jobs.json asynchronously — poll the queue.
const AF_QUEUE_POLL_MS = 15000;

export default function (view, params) {
    const fields = ['DeviceToken', 'EnablePlaybackEnforcement',
        'EnforcementMode', 'ClaimSessions', 'EnforceLanguageMutesOnUnknownAudioTrack', 'MinSeverity', 'OnlyReviewed',
        'MuteLeadMs', 'MuteTailMs', 'SkipLeadMs', 'SkipLandingMs',
        'ClusterSkipGapMs', 'UserSeekGraceMs', 'SeekStrategy', 'SeekHttpBaseUrl', 'JellyfinApiKey',
        'EnableLanguage', 'EnableSexNudity', 'EnableViolence', 'EnableSubstances', 'EnableMisc',
        'TelemetryEnabled'];

    function el(id) { return view.querySelector('#' + id); }

    // The Community registry URL is hardcoded in the plugin (production app) —
    // the Connection section renders it as a link (#afCommunityUrl) rather than
    // an editable field. The server also ignores any baseUrl sent for the
    // registry probe and uses its own constant.
    function communityRegistryUrl() {
        const link = el('afCommunityUrl');
        return link ? (link.getAttribute('href') || '').trim() : '';
    }

    function setStatus(msg, cls) {
        const s = el('AfCfgStatus');
        if (!s) return;
        s.textContent = msg;
        s.className = cls || '';
        if (cls === 'ok') setTimeout(function () { if (s.textContent === msg) { s.textContent = ''; s.className = ''; } }, 3000);
    }

    // Sidebar nav switching
    function selectSection(name) {
        const nav = el('afNav');
        if (!nav) return;
        nav.querySelectorAll('button[data-section]').forEach(function (btn) {
            btn.classList.toggle('active', btn.getAttribute('data-section') === name);
        });
        el('afSections').querySelectorAll('section[data-section]').forEach(function (sec) {
            sec.classList.toggle('active', sec.getAttribute('data-section') === name);
            sec.classList.remove('dimmed');
            sec.style.display = '';
        });
        el('afSearchEmpty').style.display = 'none';
        // The footer Save bar writes PluginConfiguration ONLY (connection,
        // enforcement, timing, categories, advanced). Generation and Users
        // have their own save buttons (POST /AngelFin/generation-config and
        // /AngelFin/prefs/save), and the Dashboard section is all embedded
        // cards posting directly — hide the bar there so it is not dead UI.
        const saveBar = el('afSaveBar');
        if (saveBar) {
            saveBar.style.display =
                ['connection', 'enforcement', 'timing', 'categories', 'advanced'].indexOf(name) >= 0
                    ? ''
                    : 'none';
        }
        // The Dashboard section opens on its Overview inner tab every time.
        if (name === 'dashboard') selectDashTab('overview');
    }

    function bindNav() {
        const nav = el('afNav');
        if (!nav) return;
        nav.addEventListener('click', function (ev) {
            const btn = ev.target.closest('button[data-section]');
            if (!btn || btn.disabled) return;
            afAutoLanded = false;
            selectSection(btn.getAttribute('data-section'));
        });
    }

    // Search across sections: show matching sections
    function bindSearch() {
        const search = el('afSearch');
        if (!search) return;
        search.addEventListener('input', function () {
            const q = search.value.trim().toLowerCase();
            const nav = el('afNav');
            if (!q) { selectSection(nav.querySelector('button.active').getAttribute('data-section')); return; }
            const sections = el('afSections').querySelectorAll('section[data-section]');
            let any = false;
            sections.forEach(function (sec) {
                // Locked sections stay hidden from search until the gate opens.
                const locked = !afConnectionOk && sec.getAttribute('data-section') !== 'connection';
                const match = !locked && sec.textContent.toLowerCase().indexOf(q) !== -1;
                sec.style.display = match ? 'block' : 'none';
                sec.classList.toggle('dimmed', match);
                sec.classList.remove('active');
                if (match) any = true;
            });
            el('afSearchEmpty').style.display = any ? 'none' : 'block';
        });
    }

    // Dirty tracking: Save stays disabled until a field differs from the loaded baseline.
    let baseline = {};

    function snapshot() {
        baseline = {};
        fields.forEach(function (f) {
            const input = el(f);
            if (!input) return;
            baseline[f] = input.type === 'checkbox' ? input.checked : input.value;
        });
    }

    function isDirty() {
        return fields.some(function (f) {
            const input = el(f);
            if (!input || !(f in baseline)) return false;
            return input.type === 'checkbox' ? input.checked !== baseline[f] : input.value !== baseline[f];
        });
    }

    function refreshDirty() {
        const btn = el('afSaveBtn');
        if (btn) btn.disabled = !isDirty();
    }

    function bindDirtyTracking() {
        const form = el('AfCfgForm');
        if (!form) return;
        form.addEventListener('input', function (ev) {
            if (ev.target && ev.target.id === 'afSearch') return;
            refreshDirty();
        });
        form.addEventListener('change', refreshDirty);
        refreshDirty();
    }

    function loadConfig() {
        return window.ApiClient.getPluginConfiguration(AngelFinSettingsConfig.pluginUniqueId).then(function (config) {
            fields.forEach(function (f) {
                const input = el(f);
                if (!input) return;
                if (input.type === 'checkbox') { input.checked = !!config[f]; }
                else { input.value = config[f] !== undefined && config[f] !== null ? config[f] : ''; }
            });
            snapshot();
            refreshDirty();
        }).then(function () {
            // The saved URL + token are in the form now — decide whether the
            // rest of the settings stay locked (fail-closed on probe failure).
            checkConnectionGate();
        }).catch(function () {
            setStatus('Failed to load plugin configuration', 'err');
        });
    }

    function bindSave() {
        const form = el('AfCfgForm');
        if (!form) return;
        form.addEventListener('submit', function (ev) {
            // The merged Dashboard/Generate sections inject plugin MVC forms
            // (bindings accept/reject, prefs/save, community) inside this
            // form; their submit events bubble here — only handle OUR form.
            if (ev.target !== form) return;
            ev.preventDefault();
            setStatus('Saving…', '');
            window.ApiClient.getPluginConfiguration(AngelFinSettingsConfig.pluginUniqueId).then(function (config) {
                fields.forEach(function (f) {
                    const input = el(f);
                    if (!input) return;
                    if (input.type === 'checkbox') { config[f] = input.checked; }
                    else if (input.type === 'number') { config[f] = parseInt(input.value, 10) || 0; }
                    else { config[f] = input.value; }
                });
                return window.ApiClient.updatePluginConfiguration(AngelFinSettingsConfig.pluginUniqueId, config);
            }).then(function () {
                snapshot();
                refreshDirty();
                setStatus('Saved.', 'ok');
                // The saved connection may have changed — re-run the gate.
                checkConnectionGate();
            }, function (err) {
                setStatus('Save failed: ' + (err && err.message ? err.message : err), 'err');
            });
        });
    }

    // ---- Users section: per-user enforcement preferences ----
    const AF_USER_CATEGORIES = ['language', 'sexNudity', 'violence', 'substances', 'misc'];
    // FilterMode enum values (numeric in JSON; string variants tolerated).
    function afUserModeToSelect(mode) {
        if (mode === null || mode === undefined || mode === '' ) return 'inherit';
        if (mode === 0 || mode === 'enforce' || mode === 'Enforce') return 'enforce';
        if (mode === 1 || mode === 'notify' || mode === 'Notify') return 'notify';
        if (mode === 2 || mode === 'report-only' || mode === 'reportonly' || mode === 'ReportOnly') return 'report-only';
        return 'inherit';
    }

    function afUserEscape(text) {
        return String(text).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    }

    function setUserStatus(msg, cls) {
        const s = el('AfUsersStatus');
        if (!s) return;
        s.textContent = msg;
        s.className = cls || '';
        if (cls === 'ok') setTimeout(function () { if (s.textContent === msg) { s.textContent = ''; s.className = ''; } }, 3000);
    }

    function usersDirty() {
        const btn = el('afUsersSaveBtn');
        if (btn) btn.disabled = false;
    }

    function renderUserCard(user, prefs, customized) {
        const p = prefs || {};
        const cats = p.categories || {};
        const overrides = p.actionOverrides || {};
        const mode = afUserModeToSelect(p.mode);
        const grace = p.userSeekGraceMs !== undefined && p.userSeekGraceMs !== null ? p.userSeekGraceMs : '';

        const catRows = AF_USER_CATEGORIES.map(function (cat) {
            const checked = cats[cat] !== undefined ? !!cats[cat] : true;
            const ovr = overrides[cat] || 'default';
            return '<div class="af-user-cat">' +
                '<label><input type="checkbox" data-u-cat="' + cat + '"' + (checked ? ' checked' : '') + '> ' + afUserEscape(cat) + '</label>' +
                '<select class="ovr" data-u-ovr="' + cat + '">' +
                '<option value="default"' + (ovr === 'default' ? ' selected' : '') + '>action: default</option>' +
                '<option value="mute"' + (ovr === 'mute' ? ' selected' : '') + '>action: mute</option>' +
                '<option value="skip"' + (ovr === 'skip' ? ' selected' : '') + '>action: skip</option>' +
                '<option value="warn"' + (ovr === 'warn' ? ' selected' : '') + '>action: warn</option>' +
                '<option value="none"' + (ovr === 'none' ? ' selected' : '') + '>action: none</option>' +
                '</select></div>';
        }).join('');

        const card = document.createElement('details');
        card.className = 'af-user';
        card.setAttribute('data-u-id', user.id);
        card.innerHTML =
            '<summary><span>' + afUserEscape(user.name || user.id) + '</span>' +
            '<span class="af-user-tag' + (customized ? ' customized' : '') + '">' + (customized ? 'customized' : 'inherits defaults') + '</span></summary>' +
            '<div class="af-user-body">' +
            '<div class="field-row" style="margin-top:8px"><label>Filtering mode</label>' +
            '<select class="af-user-mode" data-u-mode>' +
            '<option value="inherit"' + (mode === 'inherit' ? ' selected' : '') + '>Use server default</option>' +
            '<option value="enforce"' + (mode === 'enforce' ? ' selected' : '') + '>Filter playback (mute &amp; skip)</option>' +
            '<option value="notify"' + (mode === 'notify' ? ' selected' : '') + '>Notify only</option>' +
            '<option value="report-only"' + (mode === 'report-only' ? ' selected' : '') + '>Dry run (log only)</option>' +
            '</select></div>' +
            '<div class="af-user-cats">' + catRows + '</div>' +
            '<div class="num-grid" style="margin-top:10px">' +
            '<div class="field-row"><label>Minimum severity (0–5)</label>' +
            '<input class="af-user-grace" type="number" min="0" max="5" data-u-sev value="' + afUserEscape(p.minSeverity !== undefined && p.minSeverity !== null ? p.minSeverity : 1) + '"></div>' +
            '<div class="field-row"><label>Manual seek grace (ms, blank = default)</label>' +
            '<input class="af-user-grace" type="number" min="0" data-u-grace value="' + afUserEscape(grace) + '"></div>' +
            '</div>' +
            '<label style="display:inline-flex;align-items:center;gap:8px;margin-top:6px;cursor:pointer">' +
            '<input type="checkbox" data-u-only-reviewed' + (p.onlyReviewed ? ' checked' : '') + '> Only filter reviewed entries for this user</label>' +
            '</div>';
        card.querySelectorAll('input, select').forEach(function (input) {
            input.addEventListener('input', usersDirty);
            input.addEventListener('change', usersDirty);
        });
        return card;
    }

    function collectUserCard(card) {
        const body = new URLSearchParams();
        body.set('userId', card.getAttribute('data-u-id'));
        body.set('mode', card.querySelector('[data-u-mode]').value);
        AF_USER_CATEGORIES.forEach(function (cat) {
            const check = card.querySelector('[data-u-cat="' + cat + '"]');
            if (check && check.checked) body.set(cat, 'on');
            const ovr = card.querySelector('[data-u-ovr="' + cat + '"]');
            if (ovr) body.set('ovr_' + cat, ovr.value);
        });
        const sev = card.querySelector('[data-u-sev]');
        if (sev && sev.value !== '') body.set('minSeverity', String(parseInt(sev.value, 10)));
        const onlyRev = card.querySelector('[data-u-only-reviewed]');
        if (onlyRev && onlyRev.checked) body.set('onlyReviewed', 'on');
        const grace = card.querySelector('[data-u-grace]');
        if (grace && grace.value !== '') body.set('userSeekGraceMs', String(parseInt(grace.value, 10)));
        return body;
    }

    // Plugin MVC JSON may be PascalCase (Id/Name/Customized/Preferences) — normalize.
    function afUserKey(obj, camel, pascal) {
        if (!obj) return undefined;
        return obj[camel] !== undefined ? obj[camel] : obj[pascal];
    }

    function loadUsers() {
        const container = el('afUsersContainer');
        if (!container || !window.fetch) return;
        afAngelFinFetch('/AngelFin/users', { headers: { 'Accept': 'application/json' } })
            .then(function (res) { if (!res.ok) throw new Error('users list failed'); return res.json(); })
            .then(function (users) {
                container.textContent = '';
                users = (users || []).map(function (u) {
                    return { id: afUserKey(u, 'id', 'Id'), name: afUserKey(u, 'name', 'Name') };
                });
                if (!users || !users.length) {
                    container.innerHTML = '<div class="field-hint">No Jellyfin users found.</div>';
                    return;
                }
                return Promise.all(users.map(function (user) {
                    return afAngelFinFetch('/AngelFin/prefs/' + encodeURIComponent(user.id), { headers: { 'Accept': 'application/json' } })
                        .then(function (res) { return res.ok ? res.json() : null; })
                        .then(function (doc) {
                            return doc ? { customized: !!afUserKey(doc, 'customized', 'Customized'), preferences: afUserKey(doc, 'preferences', 'Preferences') } : {};
                        })
                        .catch(function () { return null; });
                })).then(function (prefDocs) {
                    users.forEach(function (user, i) {
                        const doc = prefDocs[i] || {};
                        container.appendChild(renderUserCard(user, doc.preferences, !!doc.customized));
                    });
                });
            })
            .catch(function (err) {
                container.innerHTML = '<div class="field-hint">Failed to load users: ' + afUserEscape(err && err.message ? err.message : err) + '</div>';
            });
    }

    function saveUsers() {
        const container = el('afUsersContainer');
        const btn = el('afUsersSaveBtn');
        if (!container || !btn || btn.disabled) return;
        btn.disabled = true;
        setUserStatus('Saving user preferences…', '');
        const cards = Array.prototype.slice.call(container.querySelectorAll('details.af-user'));
        Promise.all(cards.map(function (card) {
            return afAngelFinFetch('/AngelFin/prefs/save', { method: 'POST', body: collectUserCard(card) })
                .then(function (res) { if (!res.ok) throw new Error('save failed for ' + card.getAttribute('data-u-id')); });
        })).then(function () {
            // Refresh customization tags / effective values from the server.
            container.querySelectorAll('details.af-user').forEach(function (card) { card.remove(); });
            const loading = document.createElement('div');
            loading.className = 'field-hint';
            loading.textContent = 'Loading users…';
            container.appendChild(loading);
            loadUsers();
            setUserStatus('User preferences saved.', 'ok');
        }, function (err) {
            btn.disabled = false;
            setUserStatus('Save failed: ' + (err && err.message ? err.message : err), 'err');
        });
    }

    function bindUsers() {
        const container = el('afUsersContainer');
        if (!container) return;
        // Users inputs sit inside AfCfgForm — keep Enter from triggering the main save.
        container.addEventListener('keydown', function (ev) {
            if (ev.key === 'Enter' && ev.target && ev.target.tagName === 'INPUT') ev.preventDefault();
        });
        const btn = el('afUsersSaveBtn');
        if (btn) btn.addEventListener('click', saveUsers);
    }

    // ---- Connection test buttons (POST /AngelFin/test-connection) ----
    // Probes use the CURRENT form values so an admin can verify URLs/tokens
    // before saving. Credential inputs are matched by target, never rendered.
    const AF_TEST_CREDENTIAL_FIELD = { registry: 'DeviceToken', jellyfinApi: 'JellyfinApiKey' };

    function setTestStatus(target, msg, cls) {
        const s = el('afTestStatus-' + target);
        if (!s) return;
        s.textContent = msg;
        s.className = 'af-test-status' + (cls ? ' ' + cls : '');
    }

    function bindConnectionTests() {
        el('afSections').querySelectorAll('.af-test-btn').forEach(function (btn) {
            btn.addEventListener('click', function () {
                const target = btn.getAttribute('data-test-target');
                const inputId = btn.getAttribute('data-test-input');
                const input = inputId ? el(inputId) : null;
                const baseUrl = target === 'registry'
                    ? communityRegistryUrl()
                    : (input ? input.value.trim() : '');
                if (!baseUrl) {
                    setTestStatus(target, target === 'registry' ? 'Registry URL is not configured.' : 'Enter a base URL first.', 'err');
                    return;
                }
                const credField = AF_TEST_CREDENTIAL_FIELD[target];
                const credInput = credField ? el(credField) : null;
                const credential = credInput ? credInput.value : '';
                btn.disabled = true;
                setTestStatus(target, 'Testing…', '');
                afAngelFinFetch('/AngelFin/test-connection', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
                    body: JSON.stringify({ target: target, baseUrl: baseUrl, credential: credential })
                }).then(function (res) {
                    if (!res.ok) throw new Error('HTTP ' + res.status);
                    return res.json();
                }).then(function (result) {
                    const latency = result.latencyMs !== undefined ? ' · ' + result.latencyMs + 'ms' : '';
                    const status = result.statusCode ? ' (HTTP ' + result.statusCode + ')' : '';
                    setTestStatus(target, (result.ok ? '✓ ' : '✗ ') + result.detail + status + latency, result.ok ? 'ok' : 'err');
                    // A registry test with the CURRENT form values also drives
                    // the section lock (Save still needed to persist it).
                    if (target === 'registry') applyConnectionGate(!!result.ok, result.detail || '');
                }).catch(function (err) {
                    setTestStatus(target, 'Test request failed: ' + (err && err.message ? err.message : err), 'err');
                }).finally(function () {
                    btn.disabled = false;
                });
            });
        });
    }

    // ---- Connection gating ----
    // Everything except Connection stays LOCKED until the registry probe
    // passes with the current URL + device token. Fail-closed: the gate
    // starts locked and only a successful probe unlocks the rest.
    const AF_GATED_SECTIONS = ['dashboard', 'enforcement', 'timing', 'categories', 'generation', 'users', 'advanced'];
    let afConnectionOk = false;
    let afConnectionChecked = false;
    let afAutoLanded = true; // true until the user clicks a nav entry themselves

    function setConnGate(msg, cls) {
        const box = el('afConnGate');
        if (!box) return;
        box.textContent = msg;
        box.className = 'af-conn-gate' + (cls ? ' ' + cls : '');
    }

    function applyConnectionGate(ok, detail) {
        afConnectionOk = ok;
        afConnectionChecked = true;
        const nav = el('afNav');
        if (nav) {
            nav.querySelectorAll('button[data-section]').forEach(function (btn) {
                if (btn.getAttribute('data-section') === 'connection') return;
                btn.disabled = !ok;
            });
        }
        if (ok) {
            setConnGate('✓ Connected — the registry accepted the device token.', 'ok');
            if (afAutoLanded) selectSection('dashboard');
            startEmbeds();
        } else {
            setConnGate('✗ Not connected' + (detail ? ' — ' + detail : '') +
                '. Every other section stays locked until the device token is registered and working. Follow the sign-up steps below, then Save.', 'err');
        }
    }

    function checkConnectionGate() {
        const baseUrl = communityRegistryUrl();
        const credEl = el('DeviceToken');
        const credential = credEl ? credEl.value : '';
        if (!baseUrl) { applyConnectionGate(false, 'no registry URL configured'); return; }
        if (!credential.trim()) { applyConnectionGate(false, 'no device token configured'); return; }
        setConnGate('Checking connection…', '');
        afAngelFinFetch('/AngelFin/test-connection', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify({ target: 'registry', baseUrl: baseUrl, credential: credential })
        }).then(function (res) {
            if (!res.ok) throw new Error('HTTP ' + res.status);
            return res.json();
        }).then(function (result) {
            applyConnectionGate(!!result.ok, result.detail || '');
        }).catch(function (err) {
            applyConnectionGate(false, 'check failed: ' + (err && err.message ? err.message : err));
        });
    }

    // ---- Generation section (PLG-108) ----
    // Generation settings are NOT PluginConfiguration: they live in
    // data/angelfin/generation-config.json behind /AngelFin/generation-config
    // and save through their own section save bar (Users-section pattern).
    const AF_GEN_CATEGORIES = ['language', 'sexNudity', 'violence', 'substances', 'misc'];
    const AF_GEN_CONFIG_KEY = {
        GenerationEnabled: 'generationEnabled',
        LlmEndpointUrl: 'llmEndpointUrl',
        LlmProvider: 'llmProvider',
        LlmApiKey: 'llmApiKey',
        LlmModel: 'llmModel',
        LlmModelAutoDetect: 'llmModelAutoDetect',
        VisionConfirmEnabled: 'visionConfirmEnabled',
        VisionSweepEnabled: 'visionSweepEnabled',
        VisionSubgridSize: 'visionSubgridSize',
        VisionEnhanceTiles: 'visionEnhanceTiles',
        VisionTileConfirmEnabled: 'visionTileConfirmEnabled',
        VisionAutoSkipConfirmed: 'visionAutoSkipConfirmed',
        ImdbParentsGuideEnabled: 'imdbParentsGuideEnabled',
        SubtitleFallbackEnabled: 'subtitleFallbackEnabled'
    };

    // Plugin MVC JSON may serialize PascalCase — normalize like the Users section.
    function genKey(obj, name) {
        if (!obj) return undefined;
        const pascal = name.charAt(0).toUpperCase() + name.slice(1);
        return obj[name] !== undefined ? obj[name] : obj[pascal];
    }

    function genScopeId(cat) { return 'GenScope' + cat.charAt(0).toUpperCase() + cat.slice(1); }

    function setGenStatus(msg, cls) {
        const s = el('AfGenStatus');
        if (!s) return;
        s.textContent = msg;
        s.className = cls || '';
        if (cls === 'ok') setTimeout(function () { if (s.textContent === msg) { s.textContent = ''; s.className = ''; } }, 3000);
    }

    function setGenProbeStatus(msg, cls) {
        const s = el('afGenProbeStatus');
        if (!s) return;
        s.textContent = msg;
        s.className = 'af-test-status' + (cls ? ' ' + cls : '');
    }

    let genBaseline = null;     // snapshot after load/save — drives the section's Save button
    let genServerReady = null;  // llmGenerationReady from the last server response
    let genClearKey = false;    // "Clear saved key" clicked — drop llmApiKey on next save

    function genSnapshot() {
        genBaseline = {};
        Object.keys(AF_GEN_CONFIG_KEY).forEach(function (f) {
            const input = el(f);
            if (input) genBaseline[f] = input.type === 'checkbox' ? input.checked : input.value;
        });
        AF_GEN_CATEGORIES.forEach(function (cat) {
            const input = el(genScopeId(cat));
            genBaseline['scope:' + cat] = input ? input.checked : true;
        });
    }

    function genDirtyNow() {
        if (!genBaseline) return false;
        return Object.keys(AF_GEN_CONFIG_KEY).some(function (f) {
            const input = el(f);
            if (!input || !(f in genBaseline)) return false;
            return input.type === 'checkbox' ? input.checked !== genBaseline[f] : input.value !== genBaseline[f];
        }) || AF_GEN_CATEGORIES.some(function (cat) {
            const input = el(genScopeId(cat));
            return input ? input.checked !== genBaseline['scope:' + cat] : false;
        });
    }

    function genMarkDirty() {
        const btn = el('afGenSaveBtn');
        if (btn) btn.disabled = !genDirtyNow();
    }

    // Ready/not-ready mirrors the server's LlmGenerationReady (enabled + endpoint);
    // the saved-state server value wins while the form is unmodified.
    function refreshGenReady() {
        const box = el('afGenReady');
        if (!box) return;
        const enabled = el('GenerationEnabled').checked;
        const endpoint = el('LlmEndpointUrl').value.trim();
        const model = el('LlmModel').value.trim();
        let cls = '', msg;
        if (!enabled) {
            msg = 'Generation is off — nothing is sent to any LLM endpoint.';
        } else if (!endpoint) {
            cls = 'err';
            msg = 'Not ready — configure an LLM endpoint URL (or turn generation off).';
        } else {
            cls = 'ok';
            const anthropic = (el('LlmProvider') || {}).value === 'anthropic';
            msg = 'Ready — drafts will be generated via ' + endpoint + (anthropic ? ' (Anthropic)' : '') +
                (el('LlmModelAutoDetect').checked
                    ? ' with model auto-detection' + (model ? ' (fallback: ' + model + ')' : '')
                    : ' using ' + model) + '.';
        }
        if (genServerReady !== null && !genDirtyNow()) {
            if (genServerReady && cls !== 'ok') { cls = 'ok'; msg = 'Ready — the saved generation settings are active.'; }
            else if (!genServerReady && cls === 'ok') { cls = ''; msg = 'Generation is on, but the saved settings are not ready — review and save.'; }
        }
        box.textContent = msg;
        box.className = 'af-gen-ready' + (cls ? ' ' + cls : '');
    }

    function renderGenModels(models, selected) {
        const wrap = el('afGenModels');
        if (!wrap) return;
        wrap.textContent = '';
        (models || []).forEach(function (id) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'af-gen-model-btn' + (id === selected ? ' selected' : '');
            btn.textContent = id;
            btn.addEventListener('click', function () {
                const modelInput = el('LlmModel');
                if (modelInput) modelInput.value = id;
                const auto = el('LlmModelAutoDetect');
                if (auto) auto.checked = false; // a picked model must survive job-start auto-detection
                wrap.querySelectorAll('.af-gen-model-btn').forEach(function (b) { b.classList.toggle('selected', b === btn); });
                genMarkDirty();
                refreshGenReady();
            });
            wrap.appendChild(btn);
        });
    }

    function probeGenModels() {
        const btn = el('afGenProbeBtn');
        if (!btn || btn.disabled) return;
        const endpoint = el('LlmEndpointUrl').value.trim();
        if (!endpoint) {
            setGenProbeStatus('Enter an LLM endpoint URL first.', 'err');
            return;
        }
        btn.disabled = true;
        setGenProbeStatus('Detecting…', '');
        const body = { baseUrl: endpoint, provider: (el('LlmProvider') || {}).value || 'openai' };
        const typedKey = el('LlmApiKey') ? el('LlmApiKey').value : '';
        if (typedKey) body.apiKey = typedKey; // otherwise the server falls back to the saved key
        afAngelFinFetch('/AngelFin/generation-config/models', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify(body)
        }).then(function (res) {
            if (!res.ok) throw new Error('HTTP ' + res.status);
            return res.json();
        }).then(function (result) {
            const http = result.statusCode ? ' (HTTP ' + result.statusCode + ')' : '';
            setGenProbeStatus((result.ok ? '✓ ' : '✗ ') + (result.detail || '') + http, result.ok ? 'ok' : 'err');
            renderGenModels(result.models, result.selectedModel);
            if (result.ok && result.selectedModel && el('LlmModelAutoDetect').checked && !el('LlmModel').value.trim()) {
                el('LlmModel').value = result.selectedModel;
                genMarkDirty();
                refreshGenReady();
            }
        }).catch(function (err) {
            setGenProbeStatus('Detect request failed: ' + (err && err.message ? err.message : err), 'err');
        }).finally(function () {
            btn.disabled = false;
        });
    }

    function loadGeneration() {
        if (!window.fetch) return;
        afAngelFinFetch('/AngelFin/generation-config', { headers: { 'Accept': 'application/json' } })
            .then(function (res) { if (!res.ok) throw new Error('HTTP ' + res.status); return res.json(); })
            .then(function (config) {
                Object.keys(AF_GEN_CONFIG_KEY).forEach(function (f) {
                    const input = el(f);
                    if (!input) return;
                    if (f === 'LlmApiKey') {
                        // The saved key is never echoed — show that one exists, keep the field blank.
                        input.value = '';
                        input.placeholder = genKey(config, 'llmApiKeySet') ? '•••• saved — type to replace' : '••••••••';
                        return;
                    }
                    const value = genKey(config, AF_GEN_CONFIG_KEY[f]);
                    if (input.type === 'checkbox') { input.checked = !!value; }
                    else { input.value = value !== undefined && value !== null ? value : ''; }
                });
                const scope = genKey(config, 'categoryScope') || {};
                AF_GEN_CATEGORIES.forEach(function (cat) {
                    const input = el(genScopeId(cat));
                    if (input) input.checked = scope[cat] !== undefined ? !!scope[cat] : true;
                });
                genServerReady = !!genKey(config, 'llmGenerationReady');
                genClearKey = false;
                genSnapshot();
                genMarkDirty();
                refreshGenReady();
            })
            .catch(function () {
                setGenStatus('Failed to load generation settings.', 'err');
            });
    }

    function saveGeneration() {
        const btn = el('afGenSaveBtn');
        if (!btn || btn.disabled) return;
        btn.disabled = true;
        setGenStatus('Saving generation settings…', '');
        const scope = {};
        AF_GEN_CATEGORIES.forEach(function (cat) {
            const input = el(genScopeId(cat));
            scope[cat] = !!(input && input.checked);
        });
        const payload = {
            generationEnabled: el('GenerationEnabled').checked,
            llmEndpointUrl: el('LlmEndpointUrl').value.trim(),
            llmProvider: (el('LlmProvider') || {}).value || 'openai',
            llmModel: el('LlmModel').value.trim(),
            llmModelAutoDetect: el('LlmModelAutoDetect').checked,
            visionConfirmEnabled: el('VisionConfirmEnabled').checked,
            visionSweepEnabled: el('VisionSweepEnabled').checked,
            visionSubgridSize: el('VisionSubgridSize') ? (parseInt(el('VisionSubgridSize').value, 10) || 0) : 5,
            visionEnhanceTiles: el('VisionEnhanceTiles') ? el('VisionEnhanceTiles').checked : true,
            visionTileConfirmEnabled: el('VisionTileConfirmEnabled') ? el('VisionTileConfirmEnabled').checked : true,
            visionAutoSkipConfirmed: el('VisionAutoSkipConfirmed') ? el('VisionAutoSkipConfirmed').checked : false,
            imdbParentsGuideEnabled: el('ImdbParentsGuideEnabled') ? el('ImdbParentsGuideEnabled').checked : false,
            subtitleFallbackEnabled: el('SubtitleFallbackEnabled').checked,
            categoryScope: scope
        };
        const typedKey = el('LlmApiKey') ? el('LlmApiKey').value : '';
        if (typedKey) payload.llmApiKey = typedKey;
        else if (genClearKey) payload.llmApiKeyClear = 'true';
        afAngelFinFetch('/AngelFin/generation-config', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify(payload)
        }).then(function (res) {
            return res.json().then(function (body) { return { ok: res.ok, body: body }; });
        }).then(function (r) {
            if (!r.ok) {
                throw new Error(r.body && r.body.error ? r.body.error : 'Save failed (HTTP error).');
            }
            genServerReady = !!genKey(r.body, 'llmGenerationReady');
            genClearKey = false;
            const keyInput = el('LlmApiKey');
            if (keyInput) {
                keyInput.value = '';
                keyInput.placeholder = genKey(r.body, 'llmApiKeySet') ? '•••• saved — type to replace' : '••••••••';
            }
            genSnapshot();
            genMarkDirty();
            refreshGenReady();
            setGenStatus('Saved.', 'ok');
        }, function (err) {
            btn.disabled = false;
            setGenStatus('Save failed: ' + (err && err.message ? err.message : err), 'err');
        });
    }

    function bindGeneration() {
        const section = el('afSec-generation');
        if (!section) return;
        // Generation inputs sit inside AfCfgForm — keep Enter from triggering the main save.
        section.addEventListener('keydown', function (ev) {
            if (ev.key === 'Enter' && ev.target && (ev.target.tagName === 'INPUT' || ev.target.tagName === 'SELECT')) ev.preventDefault();
        });
        section.querySelectorAll('input[type="checkbox"], input[type="text"], input[type="password"]').forEach(function (input) {
            input.addEventListener('input', function () { genMarkDirty(); refreshGenReady(); });
            input.addEventListener('change', function () { genMarkDirty(); refreshGenReady(); });
        });
        section.querySelectorAll('select').forEach(function (sel) {
            sel.addEventListener('change', function () { genMarkDirty(); refreshGenReady(); });
        });
        const clearKeyBtn = el('afGenKeyClearBtn');
        if (clearKeyBtn) clearKeyBtn.addEventListener('click', function () {
            genClearKey = true;
            const input = el('LlmApiKey');
            if (input) { input.value = ''; input.placeholder = '••••••••'; }
            genMarkDirty();
        });
        const probeBtn = el('afGenProbeBtn');
        if (probeBtn) probeBtn.addEventListener('click', probeGenModels);
        const saveBtn = el('afGenSaveBtn');
        if (saveBtn) saveBtn.addEventListener('click', saveGeneration);
    }

    // ---- Merged Dashboard / Generate sections (former standalone menu items) ----
    // The cards are fetched same-origin from /AngelFin and /AngelFin/generate;
    // the plugin MVC API endpoints (generation-search, generation-jobs,
    // prefs/save, users, community, bindings) drive the behaviors directly.
    function fetchDoc(url) {
        return afAngelFinFetch(url, { headers: { 'Accept': 'text/html' } })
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

    let pollTimer = null;
    let liveTimer = null;
    let livePollStopped = false;

    function stopPolling() {
        livePollStopped = true;
        if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
        if (liveTimer) { clearTimeout(liveTimer); liveTimer = null; }
    }

    function afFormatDuration(sec) {
        if (sec === null || sec === undefined || !isFinite(sec)) return '–';
        const s = Math.max(0, Math.round(sec));
        const h = Math.floor(s / 3600);
        const m = Math.floor((s % 3600) / 60);
        const r = s % 60;
        if (h > 0) return h + 'h ' + m + 'm ' + r + 's';
        if (m > 0) return m + 'm ' + String(r).padStart(2, '0') + 's';
        return r + 's';
    }

    function renderGenerationLive(live) {
        const box = el('afGenLiveBox');
        if (!box) return;
        if (!live || live.status === 'idle') {
            box.innerHTML = '<div class="af-live-card"><div class="af-live-title"><span class="af-live-dot"></span>Live progress: idle</div><div class="af-live-sub" style="margin:4px 0 0">Queue a movie or episode below to watch sheet-by-sheet scanning, elapsed time, ETA, and hits live.</div></div>';
            return;
        }
        const status = String(live.status || 'idle').toLowerCase();
        const pct = Math.max(0, Math.min(100, Number(live.percent || 0)));
        const stageText = live.totalStages > 0
            ? 'Stage ' + live.stageIndex + '/' + live.totalStages + (live.stageDisplayName ? ' · ' + live.stageDisplayName : '')
            : (live.stageDisplayName || status);
        const unitText = live.unitTotal > 0
            ? (live.unitCurrent + '/' + live.unitTotal + (live.unitLabel ? ' ' + live.unitLabel + (live.unitTotal === 1 ? '' : 's') : ''))
            : '–';
        const speedText = (live.avgSecondsPerUnit !== null && live.avgSecondsPerUnit !== undefined)
            ? (live.avgSecondsPerUnit + 's/' + (live.unitLabel || 'unit'))
            : '–';
        const etaText = live.active ? afFormatDuration(live.estimatedRemainingSeconds) : '–';
        const logs = Array.isArray(live.recentLogs) ? live.recentLogs : [];
        const logHtml = logs.length > 0
            ? '<pre class="af-live-log">' + afUserEscape(logs.join('\n')) + '</pre>'
            : '';

        box.innerHTML = '<div class="af-live-card ' + afUserEscape(status) + '">'
            + '<div class="af-live-head">'
            + '<div class="af-live-title"><span class="af-live-dot"></span>'
            + afUserEscape(live.itemTitle || live.jobId || 'Generation job')
            + ' <span class="status-pill ' + (status === 'completed' ? 'ok' : status === 'failed' ? 'err' : status === 'running' ? '' : 'warn') + '">'
            + afUserEscape(status) + '</span></div>'
            + '<span class="mono" style="font-size:12px;color:var(--af-muted)">' + pct.toFixed(1) + '%</span>'
            + '</div>'
            + '<div class="af-live-sub">' + afUserEscape(live.subDetail || live.summary || stageText) + '</div>'
            + '<div class="af-progress-track"><div class="af-progress-bar" style="width:' + pct + '%"></div></div>'
            + '<div class="af-live-stats">'
            + '<span class="af-live-chip"><strong>Stage</strong>' + afUserEscape(stageText) + '</span>'
            + '<span class="af-live-chip"><strong>Progress</strong>' + afUserEscape(unitText) + '</span>'
            + '<span class="af-live-chip"><strong>Elapsed</strong>' + afFormatDuration(live.elapsedSeconds) + '</span>'
            + '<span class="af-live-chip"><strong>Speed</strong>' + afUserEscape(speedText) + '</span>'
            + '<span class="af-live-chip"><strong>ETA</strong>' + etaText + '</span>'
            + '<span class="af-live-chip"><strong>Hits</strong>' + String(live.hitsFound || 0) + '</span>'
            + '</div>'
            + logHtml
            + '</div>';
        const logEl = box.querySelector('.af-live-log');
        if (logEl) logEl.scrollTop = logEl.scrollHeight;
    }

    function pollGenerationLive() {
        if (livePollStopped) return;
        if (liveTimer) { clearTimeout(liveTimer); liveTimer = null; }
        afAngelFinFetch('/AngelFin/generation-live', { headers: { 'Accept': 'application/json' } })
            .then(function (res) { return res.ok ? res.json() : null; })
            .then(function (body) {
                if (livePollStopped) return;
                const live = body && body.live ? body.live : null;
                renderGenerationLive(live);
                const nextMs = live && live.active ? 2000 : 8000;
                liveTimer = setTimeout(pollGenerationLive, nextMs);
            })
            .catch(function () {
                if (!livePollStopped) liveTimer = setTimeout(pollGenerationLive, 8000);
            });
    }

    // ---- Generation movie picker (the /AngelFin inline script's behavior) ----
    function bindPicker(scope) {
        const input = scope.querySelector('#gen-search-input');
        const btn = scope.querySelector('#gen-search-btn');
        const statusEl = scope.querySelector('#gen-search-status');
        const results = scope.querySelector('#gen-search-results');
        if (!input || !btn || !statusEl || !results) return; // section without the picker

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

        function pad2(n) {
            n = Number(n);
            return (n < 10 ? '0' : '') + n;
        }

        function seriesBatchCell(batch) {
            if (!batch) { return "<span class='muted'>no job</span>"; }
            const st = String(batch.status || '').toLowerCase();
            const cls = { completed: 'ok', running: 'ok', queued: 'warn', partial: 'warn', failed: 'err', cancelled: 'err' }[st] || 'warn';
            return pill(st, cls);
        }

        function submitSeries(seriesId, regenerate, panel) {
            const seasons = [];
            Array.prototype.forEach.call(panel.querySelectorAll('.gen-season-cb'), function (cb) {
                if (cb.checked) { seasons.push(parseInt(cb.value, 10)); }
            });
            if (!seasons.length) {
                statusEl.textContent = 'select at least one season';
                return;
            }
            statusEl.textContent = 'Queueing generation…';
            const payload = { seriesItemId: seriesId, seasons: seasons };
            if (regenerate) { payload.regenerate = true; }
            afAngelFinFetch('/AngelFin/generation-jobs', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(payload)
            })
                .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
                .then(function (res) {
                    if (!res.ok || !res.body || res.body.error) {
                        statusEl.textContent = (res.body && res.body.error) || 'Queueing failed.';
                        return;
                    }
                    if (res.body.created) {
                        statusEl.textContent = 'Series generation queued — refreshing…';
                        setTimeout(refreshQueues, 800);
                        setTimeout(pollGenerationLive, 400);
                    } else {
                        statusEl.textContent = 'Already queued/running — duplicate request, nothing new queued.';
                    }
                })
                .catch(function () { statusEl.textContent = 'Queueing failed.'; });
        }

        function openSeasonPanel(buttonEl, seriesId, regenerate) {
            const row = buttonEl && buttonEl.closest ? buttonEl.closest('tr') : null;
            Array.prototype.forEach.call(results.querySelectorAll('.gen-series-panel'), function (el) { el.remove(); });
            statusEl.textContent = 'Loading episodes…';
            afAngelFinFetch('/AngelFin/generation-episodes?seriesItemId=' + encodeURIComponent(seriesId))
                .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
                .then(function (res) {
                    if (!res.ok || !res.body || res.body.ok === false || res.body.error) {
                        statusEl.textContent = (res.body && res.body.error) || 'Failed to load episodes.';
                        return;
                    }
                    statusEl.textContent = '';
                    const episodes = res.body.episodes || [];
                    const seasons = [];
                    episodes.forEach(function (ep) {
                        if (seasons.indexOf(ep.seasonNumber) === -1) { seasons.push(ep.seasonNumber); }
                    });
                    seasons.sort(function (a, b) { return a - b; });
                    let html = "";
                    seasons.forEach(function (season) {
                        const label = season === 0 ? 'Season 0 (Specials)' : 'Season ' + season;
                        const checked = season === 0 ? '' : ' checked';
                        html += "<div class='gen-season'><label><input type='checkbox' class='gen-season-cb' value='" + esc(season) + "'" + checked + "/> " + esc(label) + "</label>";
                        episodes.forEach(function (ep) {
                            if (ep.seasonNumber !== season) { return; }
                            html += "<div class='gen-ep'><span class='mono'>S" + pad2(ep.seasonNumber) + "E" + pad2(ep.episodeNumber) + "</span> " + esc(ep.title) + "</div>";
                        });
                        html += "</div>";
                    });
                    html += "<div class='gen-series-actions'><button class='btn btn-p gen-series-confirm' type='button'>" + (regenerate ? 'Regenerate selected' : 'Generate selected') + "</button> <a class='gen-series-cancel' href='#'>Cancel</a></div>";
                    const panel = document.createElement('tr');
                    panel.className = 'gen-series-panel';
                    panel.innerHTML = "<td colspan='6'>" + html + "</td>";
                    if (row && row.parentNode) { row.parentNode.insertBefore(panel, row.nextSibling); }
                    const cancel = panel.querySelector('.gen-series-cancel');
                    if (cancel) {
                        cancel.addEventListener('click', function (e) {
                            e.preventDefault();
                            panel.remove();
                            statusEl.textContent = '';
                        });
                    }
                    const confirm = panel.querySelector('.gen-series-confirm');
                    if (confirm) {
                        confirm.addEventListener('click', function () { submitSeries(seriesId, regenerate, panel); });
                    }
                })
                .catch(function () { statusEl.textContent = 'Failed to load episodes.'; });
        }

        function render(items) {
            if (!items.length) {
                results.innerHTML = "<p class='muted'>No movies or series matched.</p>";
                return;
            }
            let html = "<table><tr><th>Title</th><th>Year</th><th>Type</th><th>Filter</th><th>Latest job</th><th></th></tr>";
            items.forEach(function (it) {
                const isSeries = String(it.kind || 'movie').toLowerCase() === 'series';
                let actions;
                let latestCell;
                let typeCell;
                if (isSeries) {
                    actions = "<button class='btn btn-p gen-series-generate' type='button' data-series-id='" + esc(it.itemId) + "'>Generate series</button>";
                    const sbStatus = it.seriesBatch ? String(it.seriesBatch.status || '').toLowerCase() : '';
                    if (it.hasFilter || sbStatus === 'completed' || sbStatus === 'partial') {
                        actions += " <button class='btn gen-series-regenerate' type='button' data-series-id='" + esc(it.itemId) + "'>Regenerate series</button>";
                    }
                    latestCell = seriesBatchCell(it.seriesBatch);
                    typeCell = pill('series', 'ok');
                } else {
                    actions = "<button class='btn btn-p gen-generate' type='button' data-item-id='" + esc(it.itemId) + "'>Generate</button>";
                    // Show Regenerate when a filter is already loaded OR the
                    // latest job completed (e.g. filter removed locally or
                    // published-only): plain Generate dedupes against the
                    // completed job and would be a no-op either way.
                    if (it.hasFilter || (it.job && String(it.job.status).toLowerCase() === 'completed')) {
                        actions += " <button class='btn gen-regenerate' type='button' data-item-id='" + esc(it.itemId) + "'>Regenerate</button>";
                    }
                    latestCell = jobCell(it.job);
                    typeCell = "<span class='muted'>movie</span>";
                }
                html += "<tr><td>" + esc(it.name) + "</td><td class='mono'>" + esc(it.year === null || it.year === undefined ? '-' : it.year) + "</td>"
                    + "<td>" + typeCell + "</td>"
                    + "<td>" + (it.hasFilter ? pill('filter loaded', 'ok') : "<span class='muted'>no filter</span>") + "</td>"
                    + "<td>" + latestCell + "</td>"
                    + "<td>" + actions + "</td></tr>";
            });
            results.innerHTML = html + "</table>";
            Array.prototype.forEach.call(results.querySelectorAll('.gen-generate'), function (b) {
                b.addEventListener('click', function () { generate(b.getAttribute('data-item-id')); });
            });
            Array.prototype.forEach.call(results.querySelectorAll('.gen-regenerate'), function (b) {
                b.addEventListener('click', function () { generate(b.getAttribute('data-item-id'), true); });
            });
            Array.prototype.forEach.call(results.querySelectorAll('.gen-series-generate'), function (b) {
                b.addEventListener('click', function () { openSeasonPanel(b, b.getAttribute('data-series-id'), false); });
            });
            Array.prototype.forEach.call(results.querySelectorAll('.gen-series-regenerate'), function (b) {
                b.addEventListener('click', function () { openSeasonPanel(b, b.getAttribute('data-series-id'), true); });
            });
        }

        function search() {
            statusEl.textContent = 'Searching…';
            afAngelFinFetch('/AngelFin/generation-search?limit=20&q=' + encodeURIComponent(input.value.trim()))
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

        function generate(itemId, regenerate) {
            statusEl.textContent = 'Queueing generation…';
            afAngelFinFetch('/AngelFin/generation-jobs', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(regenerate ? { itemId: itemId, regenerate: true } : { itemId: itemId })
            })
                .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
                .then(function (res) {
                    if (!res.ok) {
                        statusEl.textContent = (res.body && res.body.error) || 'Queueing failed.';
                        return;
                    }
                    if (res.body.created) {
                        statusEl.textContent = (regenerate ? 'Regeneration' : 'Generation') + ' job queued — refreshing…';
                        setTimeout(refreshQueues, 800);
                        setTimeout(pollGenerationLive, 400);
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

    // Shared POST flow for /AngelFin/* actions (all native forms are
    // converted to scripted afAngelFinFetch requests carrying the Jellyfin
    // Authorization header; tokens are never in URLs or markup). Result
    // documents are imported as their server-rendered card in place, so
    // community fetch, publish confirmation, publish-as-new and result pages
    // stay in-shell and forms inside them are caught by the delegated submit
    // interceptor. Ordinary responses just call reload().
    function postAngelFinFlow(action, formData, scope, reload) {
        clearNote(scope);
        return afAngelFinFetch(action, { method: 'POST', body: formData })
            .then(function (res) {
                if (!res.ok) throw new Error('HTTP ' + res.status);
                return res.text();
            })
            .then(function (text) {
                const resultDoc = new DOMParser().parseFromString(text, 'text/html');
                // Any server-rendered result/confirmation card (including the
                // Deploy from Community, Publish draft to Community, result and
                // publish-as-new cards) is imported in place so its form is
                // handled by the delegated scripted-submit interceptor below.
                const flowCard = Array.prototype.slice
                    .call(resultDoc.querySelectorAll('.card'))
                    .filter(function (card) {
                        return !!card.querySelector('.card-hd h2');
                    })[0];
                if (flowCard) {
                    while (scope.firstChild) scope.removeChild(scope.firstChild);
                    scope.appendChild(document.importNode(flowCard, true));
                    dashDoc = null;
                    AF_DASH_TABS.forEach(function (tab) {
                        const embed = dashEmbedOf(tab);
                        if (embed) embed.removeAttribute('data-loaded');
                    });
                } else {
                    reload();
                }
            })
            .catch(function (err) {
                showNote(scope, 'Request failed: ' + (err && err.message ? err.message : err));
            });
    }

    // Plugin form posts (bindings accept/reject, prefs/save, community
    // fetch/report) submit via fetch and re-render in place so the
    // user never leaves the Jellyfin shell. Idempotent per scope: in-place
    // re-renders reuse the same container element, so a repeated bindForms
    // call must not stack duplicate submit listeners.
    function bindForms(scope, reload) {
        if (!scope || scope.getAttribute('data-forms-bound') === '1') return;
        scope.setAttribute('data-forms-bound', '1');
        scope.addEventListener('submit', function (ev) {
            const form = ev.target;
            if (!form || form.tagName !== 'FORM') return;
            const action = form.getAttribute('action') || '';
            if (action.indexOf('/AngelFin/') !== 0) return;
            ev.preventDefault();
            const confirmMsg = form.getAttribute('data-confirm');
            if (confirmMsg && !window.confirm(confirmMsg)) return;
            postAngelFinFlow(action, new FormData(form), scope, reload);
        });
        // The confirm/result pages carry a "← back to dashboard" / "Cancel"
        // link to /AngelFin — in-shell that must not navigate; reload the
        // tabs instead.
        scope.addEventListener('click', function (ev) {
            const a = ev.target && ev.target.closest ? ev.target.closest('a[href="/AngelFin"]') : null;
            if (!a || !scope.contains(a)) return;
            ev.preventDefault();
            dashDoc = null;
            AF_DASH_TABS.forEach(function (tab) {
                const embed = dashEmbedOf(tab);
                if (embed) embed.removeAttribute('data-loaded');
            });
            const panel = scope.closest ? scope.closest('[data-tab-panel]') : null;
            reloadDashTabs(panel ? panel.getAttribute('data-tab-panel') : null);
        });
    }

    // ---- Browse Community card (the /AngelFin inline script's behavior) ----
    // Search the public Community registry listing via the same-origin
    // /AngelFin/community/browse proxy (no credential headers — same origin
    // as Jellyfin) and render rows whose per-row Install button POSTs to the
    // existing /AngelFin/community/fetch endpoint through postAngelFinFlow.
    // The rows render inside AfCfgForm, where a nested <form> built via
    // innerHTML is DROPPED by the HTML parser (form pointer is already set),
    // so the control must be a type='button' with delegated click handling.
    // Delegated listeners on the embed scope + a data-browse-bound guard keep
    // this idempotent across in-place re-renders (mirrors bindForms).
    function browseSearch(scope) {
        const input = scope.querySelector('#afBrowseQ');
        const results = scope.querySelector('#afBrowseResults');
        if (!input || !results) return;

        function esc(s) {
            const d = document.createElement('div');
            d.textContent = s === null || s === undefined ? '' : String(s);
            return d.innerHTML;
        }

        function render(data) {
            const items = data.items || [];
            if (!items.length) {
                results.innerHTML = "<p class='muted'>No Community filters matched.</p>";
                return;
            }
            let html = "<p class='muted'>showing " + items.length + " of " +
                esc(data.total === null || data.total === undefined ? '?' : data.total) + " published filters</p>";
            html += "<table><tr><th>Title</th><th>Edition</th><th>Mute</th><th>Skip</th><th></th></tr>";
            items.forEach(function (it, i) {
                const title = esc(it.title || 'Unknown') + " (" + esc(it.year === null || it.year === undefined ? '-' : it.year) + ")";
                const install = "<button type='button' class='btn btn-p af-browse-install' id='afBrowseInstall" + i + "' data-filter-id='" + esc(it.filterId || '') + "'>Install</button>";
                html += "<tr><td>" + title + "</td><td>" + esc(it.editionName || '-') + "</td>"
                    + "<td class='mono'>" + esc(it.muteCount === null || it.muteCount === undefined ? '-' : it.muteCount) + "</td>"
                    + "<td class='mono'>" + esc(it.skipCount === null || it.skipCount === undefined ? '-' : it.skipCount) + "</td>"
                    + "<td>" + install + "</td></tr>";
            });
            results.innerHTML = html + "</table>";
        }

        results.innerHTML = "<p class='muted'>Searching…</p>";
        afAngelFinFetch('/AngelFin/community/browse?page=1&q=' + encodeURIComponent(input.value.trim()))
            .then(function (r) { return r.json().then(function (body) { return { ok: r.ok, body: body }; }); })
            .then(function (res) {
                if (!res.ok || !res.body || !res.body.ok) {
                    results.innerHTML = "<p class='muted'>" + esc((res.body && res.body.error) || 'Browse failed.') + "</p>";
                    return;
                }
                render(res.body);
            })
            .catch(function () { results.innerHTML = "<p class='muted'>Browse failed.</p>"; });
    }

    function bindBrowse(scope, reload) {
        if (!scope || scope.getAttribute('data-browse-bound') === '1') return;
        scope.setAttribute('data-browse-bound', '1');
        reload = reload || function () { reloadDashTabs('browse'); };
        scope.addEventListener('click', function (ev) {
            const install = ev.target && ev.target.closest
                ? ev.target.closest('.af-browse-install')
                : null;
            if (install && scope.contains(install)) {
                ev.preventDefault();
                const formData = new FormData();
                formData.append('filterId', install.getAttribute('data-filter-id') || '');
                postAngelFinFlow('/AngelFin/community/fetch', formData, scope, reload);
                return;
            }
            if (ev.target && ev.target.id === 'afBrowseGo') {
                ev.preventDefault();
                browseSearch(scope);
            }
        });
        // The browse input sits inside AfCfgForm — keep Enter from triggering
        // the main save or a native form submission.
        scope.addEventListener('keydown', function (ev) {
            if (ev.key === 'Enter' && ev.target && ev.target.id === 'afBrowseQ') {
                ev.preventDefault();
                browseSearch(scope);
            }
        });
    }

    // ---- Generation tab queue polling ----
    // The Generation tab carries the full generation card (picker + queue).
    // The 15s poll refreshes its header count and the queue part — everything
    // after the picker — so an in-flight search / results in the picker
    // survive the refresh. The poll preserves the live jobs page (read from
    // the card's pager data-page attribute) so it never snaps back to page 1.
    function liveJobsPage(embed) {
        const card = generationCardOf(cardList(embed));
        const pager = card ? card.querySelector(".pager[data-pager='jobs']") : null;
        const raw = pager ? parseInt(pager.getAttribute('data-page'), 10) : 1;
        return isFinite(raw) && raw > 0 ? raw : 1;
    }

    function refreshQueues(url) {
        const embed = el('afGenEmbed');
        if (!embed || !document.body.contains(embed)
            || embed.getAttribute('data-loaded') !== '1') return;
        const target = url || (AF_GEN_URL + '?jobsPage=' + liveJobsPage(embed));
        fetchDoc(target).then(function (doc) {
            if (!document.body.contains(embed)
                || embed.getAttribute('data-loaded') !== '1') return;
            const liveCard = generationCardOf(cardList(embed));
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
            // Replace everything after the picker (queue table, pager, notes)
            // with the fresh render; keep the live picker and its search
            // results.
            while (liveResults.nextSibling) liveBody.removeChild(liveResults.nextSibling);
            let n = freshResults.nextSibling;
            while (n) {
                liveBody.appendChild(n.cloneNode(true));
                n = n.nextSibling;
            }
        }).catch(function () { /* transient — the next tick retries */ });
    }

    // ---- In-shell pager links (dashboard tab embeds) ----
    // Server-rendered Prev/Next links work natively on the standalone
    // /AngelFin and /AngelFin/generate pages. Inside the settings shell they
    // must never navigate away: the Filters tab re-fetches the target page
    // into the cached dashboard doc and re-renders in place; the Generation
    // tab re-fetches the target href and swaps only the queue portion (same
    // swap as refreshQueues, so the picker survives). Delegated on the
    // persistent embed scope with a data-pager-bound guard (idempotent across
    // in-place re-renders, mirrors bindForms).
    function bindPager(scope, tab) {
        if (!scope || scope.getAttribute('data-pager-bound') === '1') return;
        scope.setAttribute('data-pager-bound', '1');
        scope.addEventListener('click', function (ev) {
            const link = ev.target && ev.target.closest
                ? ev.target.closest('.pager a.pager-prev, .pager a.pager-next')
                : null;
            if (!link || !scope.contains(link)) return;
            const href = link.getAttribute('href');
            if (!href) return;
            ev.preventDefault();
            if (tab === 'filters') {
                fetchDoc(href).then(function (doc) {
                    dashDoc = doc;
                    renderDashCards(doc, scope, 'filters');
                }).catch(function (err) {
                    showNote(scope, 'Failed to load filters page: '
                        + (err && err.message ? err.message : err));
                });
                return;
            }
            if (tab === 'generation') {
                refreshQueues(href);
            }
        });
    }

    // ---- Filter search box (Filters tab) ----
    // The dashboard's filter search form (/AngelFin?filtersQ=) is intercepted
    // in-shell: a native submit would navigate away without the Jellyfin
    // Authorization header. The query is handled by scripted afAngelFinFetch
    // with the header and the dashboard doc is re-fetched. dashFiltersQ keeps
    // the active search across post-delete reloads (fetchDashDoc fetches dashFetchUrl).
    let dashFiltersQ = '';

    function dashFetchUrl() {
        return AF_DASH_URL + (dashFiltersQ ? '?filtersQ=' + encodeURIComponent(dashFiltersQ) : '');
    }

    function bindFilterSearch(scope, tab) {
        if (!scope || scope.getAttribute('data-filter-search-bound') === '1') return;
        scope.setAttribute('data-filter-search-bound', '1');
        scope.addEventListener('submit', function (ev) {
            const form = ev.target;
            if (!form || form.tagName !== 'FORM' || !form.classList
                || !form.classList.contains('af-filter-search')) return;
            ev.preventDefault();
            const input = form.querySelector("input[name='filtersQ']");
            dashFiltersQ = input ? input.value.trim() : '';
            clearNote(scope);
            fetchDoc(dashFetchUrl()).then(function (doc) {
                dashDoc = doc;
                renderDashCards(doc, scope, 'filters');
            }).catch(function (err) {
                showNote(scope, 'Failed to search filters: '
                    + (err && err.message ? err.message : err));
            });
        });
        scope.addEventListener('click', function (ev) {
            const link = ev.target && ev.target.closest
                ? ev.target.closest('a.af-filter-search-clear')
                : null;
            if (!link || !scope.contains(link)) return;
            ev.preventDefault();
            dashFiltersQ = '';
            clearNote(scope);
            fetchDoc(AF_DASH_URL).then(function (doc) {
                dashDoc = doc;
                renderDashCards(doc, scope, 'filters');
            }).catch(function (err) {
                showNote(scope, 'Failed to load filters: '
                    + (err && err.message ? err.message : err));
            });
        });
    }

    // ---- Filter timing synchronization panel (W1 manual timing correction) ----
    // Markup-only server HTML: the Filters table Timing button fetches the
    // panel fragment into #afSyncPanel; the panel's data-af-sync-action
    // buttons post JSON to the /AngelFin/synchronization endpoints and
    // re-render from the server. Delegated on the persistent embed scope with
    // a data-sync-bound guard (idempotent across in-place re-renders, mirrors
    // bindForms / bindBrowse). No nested <form> anywhere: the settings shell
    // wraps everything in AfCfgForm and drops nested form tags.
    function afSyncCardOf(el) {
        return el && el.closest ? el.closest('.af-sync-card') : null;
    }

    function afSyncSetNote(scope, message) {
        const note = scope.querySelector('#afSyncNote');
        if (note) note.textContent = message || '';
    }

    function afSyncIdentity(card) {
        return {
            filterId: card.getAttribute('data-filter-id') || '',
            itemId: card.getAttribute('data-item-id') || '',
            mediaSourceId: card.getAttribute('data-media-source-id') || '',
            episodeKey: card.getAttribute('data-episode-key') || '',
            revisionId: card.getAttribute('data-revision-id') || ''
        };
    }

    function afSyncRefreshPanel(card, scope) {
        const filterId = card.getAttribute('data-filter-id') || '';
        const itemId = card.getAttribute('data-item-id') || '';
        const mediaSourceId = card.getAttribute('data-media-source-id') || '';
        const episodeKey = card.getAttribute('data-episode-key') || '';
        let url = '/AngelFin/synchronization?filterId=' + encodeURIComponent(filterId);
        if (itemId) {
            url += '&itemId=' + encodeURIComponent(itemId)
                + '&mediaSourceId=' + encodeURIComponent(mediaSourceId)
                + '&episodeKey=' + encodeURIComponent(episodeKey);
        }
        return afAngelFinFetch(url)
            .then(function (r) { return r.text(); })
            .then(function (html) {
                const panel = scope.querySelector('#afSyncPanel') || card.parentNode;
                if (panel) panel.innerHTML = html;
            })
            .catch(function (err) {
                afSyncSetNote(scope, 'Failed to load synchronization panel: ' + (err && err.message ? err.message : err));
            });
    }

    function afSyncJsonPost(url, payload) {
        return afAngelFinFetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify(payload)
        }).then(function (res) {
            return res.json().then(function (body) { return { ok: res.ok, status: res.status, body: body }; });
        });
    }

    // ---- Filter synchronization settings block (Timing section) ----
    // These settings live in their own JSON store behind
    // /AngelFin/synchronization/settings (NOT PluginConfiguration), so the
    // block has its own Save button and never touches the footer save bar.
    const AF_SYNC_CONFIG_KEYS = [
        'mode', 'enabled', 'reportOnly', 'autoAnalyzeOnDownload', 'autoAnalyzeOnMatch', 'autoAcceptBinding',
        'autoApplyHighConfidence',
        'enableDriftCorrection', 'enableAudioAnalysis', 'maxAutomaticOffsetMs',
        'maxAutomaticScaleDelta', 'minConfidence', 'backgroundAnalysisConcurrency',
        'manualOffsetLimitMs', 'excessiveClippingEntryRatio', 'minMatchedAnchors',
        'minTemporalCoverage', 'minInlierRatio', 'maxMedianResidualMs',
        'maxP95ResidualMs', 'minHoldoutCoverage', 'alreadyAlignedToleranceMs',
        'minInlierToleranceMs', 'maxInlierToleranceMs', 'enableTimingOnlyMatching',
        'enableSubtitlecatFallbackForSync', 'driftMinAnchorsPerThird',
        'editionChangeMinJumpMs', 'editionChangeMinAnchorsPerSegment',
        'editionChangeMinSegments', 'driftSnapTolerance', 'timingOnlyMaxConfidence',
        'fingerprintMinMatchedAnchors', 'termAnchorSearchRangeMs', 'enableCoarseEntrySnap',
        'coarseSnapWindowMs', 'coarseSnapPadMs', 'ffmpegPath', 'audioMinConfidence',
        'audioWindowCount', 'audioWindowSeconds', 'audioValidationToleranceMs'
    ];
    const AF_SYNC_CONFIG_BOOLS = {
        enabled: true, reportOnly: true, autoAnalyzeOnDownload: true,
        autoAnalyzeOnMatch: true, autoAcceptBinding: true,
        autoApplyHighConfidence: true, enableDriftCorrection: true,
        enableAudioAnalysis: true, enableTimingOnlyMatching: true,
        enableSubtitlecatFallbackForSync: true, enableCoarseEntrySnap: true
    };
    const AF_SYNC_CONFIG_STRINGS = { ffmpegPath: true, mode: true };
    const AF_SYNC_MODE_PRESETS = {
        off: { enabled: false, reportOnly: true, autoApplyHighConfidence: false, autoAnalyzeOnDownload: false, autoAnalyzeOnMatch: false, autoAcceptBinding: false, enableDriftCorrection: false },
        analyze: { enabled: true, reportOnly: true, autoApplyHighConfidence: false, autoAnalyzeOnDownload: true, autoAnalyzeOnMatch: true, autoAcceptBinding: false, enableDriftCorrection: true },
        automatic: { enabled: true, reportOnly: false, autoApplyHighConfidence: true, autoAnalyzeOnDownload: true, autoAnalyzeOnMatch: true, autoAcceptBinding: true, enableDriftCorrection: true }
    };
    let syncCfgBaseline = null;

    function afSyncCfgInput(key) {
        return el('afSyncCfg-' + key);
    }

    function afSyncCfgValue(key) {
        const input = afSyncCfgInput(key);
        if (!input) return undefined;
        if (AF_SYNC_CONFIG_BOOLS[key]) return !!input.checked;
        if (AF_SYNC_CONFIG_STRINGS[key]) return input.value.trim();
        const raw = input.value.trim();
        if (raw === '') return undefined;
        const num = Number(raw);
        return isFinite(num) ? num : undefined;
    }

    function setSyncCfgStatus(msg, cls) {
        const s = el('AfSyncCfgStatus');
        if (!s) return;
        s.textContent = msg;
        s.className = cls || '';
        if (cls === 'ok') {
            setTimeout(function () {
                if (s.textContent === msg) { s.textContent = ''; s.className = ''; }
            }, 3000);
        }
    }

    function syncCfgSnapshot() {
        syncCfgBaseline = {};
        AF_SYNC_CONFIG_KEYS.forEach(function (key) {
            const input = afSyncCfgInput(key);
            if (!input) return;
            syncCfgBaseline[key] = AF_SYNC_CONFIG_BOOLS[key] ? !!input.checked : input.value;
        });
    }

    function syncCfgDirty() {
        if (!syncCfgBaseline) return false;
        return AF_SYNC_CONFIG_KEYS.some(function (key) {
            const input = afSyncCfgInput(key);
            if (!input || !(key in syncCfgBaseline)) return false;
            return AF_SYNC_CONFIG_BOOLS[key]
                ? !!input.checked !== syncCfgBaseline[key]
                : input.value !== syncCfgBaseline[key];
        });
    }

    function markSyncCfgDirty() {
        const btn = el('afSyncCfgSaveBtn');
        if (btn) btn.disabled = !syncCfgDirty();
    }

    function applySyncCfg(settings) {
        if (!settings) return;
        AF_SYNC_CONFIG_KEYS.forEach(function (key) {
            const input = afSyncCfgInput(key);
            if (!input) return;
            const value = settings[key] !== undefined ? settings[key] : (settings[upperFirst(key)]);
            if (AF_SYNC_CONFIG_BOOLS[key]) input.checked = !!value;
            else if (AF_SYNC_CONFIG_STRINGS[key]) input.value = value !== undefined && value !== null ? value : '';
            else input.value = value !== undefined && value !== null ? value : '';
        });
        syncCfgSnapshot();
        markSyncCfgDirty();
    }

    function upperFirst(s) { return s.charAt(0).toUpperCase() + s.slice(1); }

    function loadSyncSettings() {
        if (!el('afSyncCfgBlock') || !window.fetch) return;
        afAngelFinFetch('/AngelFin/synchronization/settings', { headers: { 'Accept': 'application/json' } })
            .then(function (res) { if (!res.ok) throw new Error('HTTP ' + res.status); return res.json(); })
            .then(function (settings) { applySyncCfg(settings); })
            .catch(function () { setSyncCfgStatus('Failed to load synchronization settings.', 'err'); });
    }

    function saveSyncSettings() {
        const btn = el('afSyncCfgSaveBtn');
        if (!btn || btn.disabled) return;
        btn.disabled = true;
        setSyncCfgStatus('Saving synchronization settings…', '');
        const payload = {};
        AF_SYNC_CONFIG_KEYS.forEach(function (key) {
            const value = afSyncCfgValue(key);
            if (value !== undefined) payload[key] = value;
        });
        afAngelFinFetch('/AngelFin/synchronization/settings', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify(payload)
        }).then(function (res) {
            return res.json().then(function (body) { return { ok: res.ok, body: body }; });
        }).then(function (r) {
            if (!r.ok || !r.body || !r.body.ok) {
                throw new Error((r.body && r.body.error) || 'Save failed.');
            }
            applySyncCfg(r.body.settings || payload);
            setSyncCfgStatus('Synchronization settings saved.', 'ok');
        }, function (err) {
            btn.disabled = false;
            setSyncCfgStatus('Save failed: ' + (err && err.message ? err.message : err), 'err');
        });
    }

    function bindSyncSettings() {
        const block = el('afSyncCfgBlock');
        if (!block) return;
        block.addEventListener('keydown', function (ev) {
            if (ev.key === 'Enter' && ev.target && ev.target.tagName === 'INPUT') ev.preventDefault();
        });
        AF_SYNC_CONFIG_KEYS.forEach(function (key) {
            const input = afSyncCfgInput(key);
            if (!input) return;
            input.addEventListener('input', markSyncCfgDirty);
            input.addEventListener('change', markSyncCfgDirty);
        });
        const saveBtn = el('afSyncCfgSaveBtn');
        if (saveBtn) saveBtn.addEventListener('click', saveSyncSettings);
        const modeSelect = el('afSyncCfg-mode');
        if (modeSelect) {
            modeSelect.addEventListener('change', function () {
                const preset = AF_SYNC_MODE_PRESETS[modeSelect.value];
                if (preset) {
                    Object.keys(preset).forEach(function (key) {
                        const input = afSyncCfgInput(key);
                        if (input) input.checked = !!preset[key];
                    });
                }
                markSyncCfgDirty();
            });
        }
        // Wave 9: background analysis queue status + Pause/Resume/Cancel/Scan
        // controls live in this static block (moved out of the per-filter
        // panel); their handlers are delegated here.
        block.addEventListener('click', function (ev) {
            const queueBtn = ev.target && ev.target.closest ? ev.target.closest('[data-af-queue-action]') : null;
            if (queueBtn && block.contains(queueBtn)) {
                ev.preventDefault();
                afSyncQueueAction(queueBtn, block);
            }
        });
        loadSyncQueueStatus();
    }

    // Wave 9: the background-analysis queue controls moved out of the
    // per-filter panel into the static Filter synchronization block of the
    // Timing settings section. Handlers are bound there (bindSyncSettings),
    // not in the panel scope. Status text is built from GET /queue.
    function afSyncQueueStatusText(q) {
        const counts = (q && q.counts) || {};
        let text = 'Queue: ' + (counts.queued || 0) + ' queued, ' + (counts.running || 0) + ' running, '
            + (counts.done || 0) + ' done, ' + (counts.failed || 0) + ' failed, ' + (counts.canceled || 0) + ' canceled';
        if (q && q.paused) text += ' (paused)';
        const lastRun = q && q.stats && q.stats.lastRun;
        if (lastRun) {
            text += ' · last run: ' + (lastRun.analyzed || 0) + ' analyzed, ' + (lastRun.linearDrift || 0)
                + ' linear drift, ' + (lastRun.needsReview || 0) + ' needs review, ' + (lastRun.failed || 0) + ' failed';
        } else {
            text += ' · no analysis runs yet';
        }
        text += ' · auto-analyze on download: ' + (q && q.autoAnalyzeOnDownload ? 'on' : 'off');
        return text;
    }

    function loadSyncQueueStatus() {
        const target = el('afSyncQueueStatus');
        if (!target || !window.fetch) return;
        afAngelFinFetch('/AngelFin/synchronization/queue', { headers: { 'Accept': 'application/json' } })
            .then(function (res) { if (!res.ok) throw new Error('HTTP ' + res.status); return res.json(); })
            .then(function (q) { target.textContent = afSyncQueueStatusText(q || {}); })
            .catch(function () { target.textContent = 'Analysis queue unavailable.'; });
    }

    function setSyncQueueNote(msg, cls) {
        const note = el('afSyncQueueNote');
        if (!note) return;
        note.textContent = msg || '';
        note.className = cls === 'ok' || cls === 'err' ? 'muted af-sync-queue-note ' + cls : 'muted af-sync-queue-note';
        if (cls === 'ok') {
            setTimeout(function () { if (note.textContent === msg) { note.textContent = ''; note.className = 'muted af-sync-queue-note'; } }, 3000);
        }
    }

    function afSyncQueueAction(btn, scope) {
        const action = btn.getAttribute('data-af-queue-action') || '';
        const urls = {
            pause: '/AngelFin/synchronization/queue/pause',
            resume: '/AngelFin/synchronization/queue/resume',
            cancel: '/AngelFin/synchronization/queue/cancel',
            scan: '/AngelFin/synchronization/queue/scan'
        };
        const url = urls[action];
        if (!url) return;
        setSyncQueueNote(action === 'scan' ? 'Scanning unprocessed filters…' : 'Updating analysis queue…');
        afSyncJsonPost(url, action === 'scan' ? { limit: 25 } : {})
            .then(function (res) {
                if (!res.ok || !res.body || !res.body.ok) {
                    setSyncQueueNote((res.body && res.body.error) || 'Queue action failed.', 'err');
                    return;
                }
                let msg = 'Analysis queue updated.';
                if (action === 'pause') msg = 'Analysis paused.';
                else if (action === 'resume') msg = 'Analysis resumed.';
                else if (action === 'cancel') msg = 'Canceled ' + (res.body.canceled || 0) + ' pending item(s).';
                else if (action === 'scan') msg = 'Enqueued ' + (res.body.enqueued || 0) + ' filter(s) for analysis.';
                setSyncQueueNote(msg, 'ok');
                loadSyncQueueStatus();
            })
            .catch(function (err) {
                setSyncQueueNote('Queue action failed: ' + (err && err.message ? err.message : err), 'err');
            });
    }

    function afSyncRenderPreview(scope, data) {
        const target = scope.querySelector('#afSyncPreview');
        if (!target) return;
        const rows = data.sample || [];
        if (!rows.length) {
            target.innerHTML = "<p class='muted'>No entries to preview.</p>";
            return;
        }
        function esc(s) {
            const d = document.createElement('div');
            d.textContent = s === null || s === undefined ? '' : String(s);
            return d.innerHTML;
        }
        let html = "<p class='muted'>Preview: " + esc(data.offsetMs) + " ms, speed " + esc(data.scaleFactor) + "</p>";
        html += "<table><tr><th>#</th><th>Original start</th><th>Adjusted start</th><th>Original end</th><th>Adjusted end</th><th>Category</th><th>Subcategory</th></tr>";
        rows.forEach(function (r) {
            html += "<tr><td class='mono'>" + esc(r.index) + "</td>"
                + "<td class='mono'>" + esc(r.originalStartMs) + "</td>"
                + "<td class='mono'>" + esc(r.adjustedStartMs) + "</td>"
                + "<td class='mono'>" + esc(r.originalEndMs) + "</td>"
                + "<td class='mono'>" + esc(r.adjustedEndMs) + "</td>"
                + "<td>" + esc(r.category) + "</td>"
                + "<td>" + esc(r.subcategory || '-') + "</td></tr>";
        });
        target.innerHTML = html + "</table>";
    }

    function afSyncHandleAction(btn, scope, reload) {
        const card = afSyncCardOf(btn);
        if (!card) return;
        const action = btn.getAttribute('data-af-sync-action') || '';
        const identity = afSyncIdentity(card);
        const input = scope.querySelector('#afSyncOffset');
        const current = input ? parseInt(input.value, 10) : parseInt(card.getAttribute('data-offset-ms') || '0', 10);
        const base = isFinite(current) ? current : 0;

        if (action === 'analyze' || action === 'reanalyze') {
            afSyncSetNote(scope, 'Analyzing timing…');
            const analyzeUrl = action === 'reanalyze'
                ? '/AngelFin/synchronization/reanalyze'
                : '/AngelFin/synchronization/analyze';
            afSyncJsonPost(analyzeUrl, identity)
                .then(function (res) {
                    if (!res.ok || !res.body || !res.body.ok) {
                        afSyncSetNote(scope, (res.body && res.body.error) || 'Analysis failed.');
                        return;
                    }
                    const resultStatus = res.body.result && res.body.result.status;
                    afSyncSetNote(scope, 'Analysis complete: ' + (resultStatus || 'done') + '.');
                    afSyncRefreshPanel(card, scope);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Analysis failed: ' + (err && err.message ? err.message : err)); });
            return;
        }

        if (action === 'fix') {
            afSyncSetNote(scope, 'Fixing timing…');
            afSyncJsonPost('/AngelFin/synchronization/fix', identity)
                .then(function (res) {
                    if (!res.ok || !res.body || !res.body.ok) {
                        afSyncSetNote(scope, (res.body && res.body.error) || 'Fix failed.');
                        return;
                    }
                    const status = res.body.result && res.body.result.status;
                    if (res.body.action === 'applied') {
                        afSyncSetNote(scope, 'Timing fixed and applied: ' + (status || 'done') + '.');
                    } else {
                        afSyncSetNote(scope, 'Needs review: ' + (res.body.reason || status || 'review') + '.');
                    }
                    afSyncRefreshPanel(card, scope);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Fix failed: ' + (err && err.message ? err.message : err)); });
            return;
        }

        if (action === 'preview') {
            const url = '/AngelFin/synchronization/preview?filterId=' + encodeURIComponent(identity.filterId)
                + '&itemId=' + encodeURIComponent(identity.itemId)
                + '&mediaSourceId=' + encodeURIComponent(identity.mediaSourceId)
                + '&episodeKey=' + encodeURIComponent(identity.episodeKey)
                + '&offsetMs=' + encodeURIComponent(base);
            afAngelFinFetch(url, { headers: { 'Accept': 'application/json' } })
                .then(function (r) { return r.json(); })
                .then(function (body) {
                    if (!body || !body.ok) {
                        afSyncSetNote(scope, (body && body.error) || 'Preview failed.');
                        return;
                    }
                    afSyncSetNote(scope, '');
                    afSyncRenderPreview(scope, body);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Preview failed: ' + (err && err.message ? err.message : err)); });
            return;
        }

        if (action === 'adjust') {
            const delta = parseInt(btn.getAttribute('data-delta-ms') || '0', 10);
            const next = base + (isFinite(delta) ? delta : 0);
            if (input) input.value = String(next);
            afSyncJsonPost('/AngelFin/synchronization/manual', Object.assign({}, identity, { offsetMs: next }))
                .then(function (res) {
                    if (!res.ok || !res.body || !res.body.ok) {
                        afSyncSetNote(scope, (res.body && res.body.error) || 'Adjust failed.');
                        return;
                    }
                    afSyncSetNote(scope, 'Timing adjustment saved.');
                    afSyncRefreshPanel(card, scope);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Adjust failed: ' + (err && err.message ? err.message : err)); });
            return;
        }

        if (action === 'apply' && btn.getAttribute('data-apply-mode') === 'approve') {
            afSyncJsonPost('/AngelFin/synchronization/approve', identity)
                .then(function (res) {
                    if (!res.ok || !res.body || !res.body.ok) {
                        afSyncSetNote(scope, (res.body && res.body.error) || 'Apply failed.');
                        return;
                    }
                    afSyncSetNote(scope, 'Correction approved for playback.');
                    afSyncRefreshPanel(card, scope);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Apply failed: ' + (err && err.message ? err.message : err)); });
            return;
        }

        if (action === 'apply' || action === 'apply-manual') {
            afSyncJsonPost('/AngelFin/synchronization/manual', Object.assign({}, identity, { offsetMs: base }))
                .then(function (res) {
                    if (!res.ok || !res.body || !res.body.ok) {
                        afSyncSetNote(scope, (res.body && res.body.error) || 'Apply failed.');
                        return;
                    }
                    afSyncSetNote(scope, 'Timing adjustment saved.');
                    afSyncRefreshPanel(card, scope);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Apply failed: ' + (err && err.message ? err.message : err)); });
            return;
        }

        if (action === 'reset') {
            afSyncJsonPost('/AngelFin/synchronization/manual/reset', identity)
                .then(function (res) {
                    if (!res.ok || !res.body || !res.body.ok) {
                        afSyncSetNote(scope, (res.body && res.body.error) || 'Reset failed.');
                        return;
                    }
                    afSyncSetNote(scope, res.body.removed ? 'Correction removed.' : 'No correction to reset.');
                    afSyncRefreshPanel(card, scope);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Reset failed: ' + (err && err.message ? err.message : err)); });
            return;
        }

        if (action === 'toggle-disable') {
            const disabled = card.getAttribute('data-disabled') !== 'true';
            afSyncJsonPost('/AngelFin/synchronization/disable', Object.assign({}, identity, { disabled: disabled }))
                .then(function (res) {
                    if (!res.ok || !res.body || !res.body.ok) {
                        afSyncSetNote(scope, (res.body && res.body.error) || 'Update failed.');
                        return;
                    }
                    afSyncSetNote(scope, disabled ? 'Synchronization disabled for this record.' : 'Synchronization enabled.');
                    afSyncRefreshPanel(card, scope);
                })
                .catch(function (err) { afSyncSetNote(scope, 'Update failed: ' + (err && err.message ? err.message : err)); });
        }
    }

    function afSyncOpenPanel(scope, filterId, scroll) {
        const panel = scope.querySelector('#afSyncPanel');
        if (!panel || !filterId) return Promise.resolve(null);
        panel.classList.add('open');
        panel.innerHTML = "<p class='muted'>Loading synchronization…</p>";
        if (scroll && panel.scrollIntoView) panel.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        return afAngelFinFetch('/AngelFin/synchronization?filterId=' + encodeURIComponent(filterId))
            .then(function (res) { return res.text(); })
            .then(function (html) {
                panel.innerHTML = html;
                return html;
            })
            .catch(function (err) {
                panel.innerHTML = "<p class='muted'>Failed to load synchronization: " + (err && err.message ? err.message : err) + "</p>";
                return null;
            });
    }

    // Wave 9: row-level Fix timing button (amber review rows) carries only
    // data-filter-id — the server resolves the default media candidate. The
    // outcome renders in #afSyncPanel (loading note → refreshed panel).
    function afSyncRowFix(btn, scope) {
        const filterId = btn.getAttribute('data-filter-id') || '';
        if (!filterId) return;
        const panel = scope.querySelector('#afSyncPanel');
        if (panel) {
            panel.classList.add('open');
            panel.innerHTML = "<p class='muted'>Fixing timing…</p>";
            if (panel.scrollIntoView) panel.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        }
        afSyncJsonPost('/AngelFin/synchronization/fix', {
            filterId: filterId,
            itemId: '',
            mediaSourceId: '',
            episodeKey: '',
            revisionId: ''
        }).then(function (res) {
            if (!res.ok || !res.body || !res.body.ok) {
                const msg = (res.body && res.body.error) || 'Fix failed.';
                if (panel) panel.innerHTML = "<div class='af-sync-card'><p class='muted'>" + msg + "</p></div>";
                return null;
            }
            return afSyncOpenPanel(scope, filterId, false);
        }).catch(function (err) {
            if (panel) {
                panel.innerHTML = "<div class='af-sync-card'><p class='muted'>Fix failed: "
                    + (err && err.message ? err.message : err) + "</p></div>";
            }
        });
    }

    function bindSync(scope, reload) {
        if (!scope || scope.getAttribute('data-sync-bound') === '1') return;
        scope.setAttribute('data-sync-bound', '1');
        scope.addEventListener('click', function (ev) {
            const open = ev.target && ev.target.closest ? ev.target.closest('.af-sync-open, [data-af-sync-open]') : null;
            if (open && scope.contains(open)) {
                ev.preventDefault();
                afSyncOpenPanel(scope, open.getAttribute('data-filter-id') || '', true);
                return;
            }
            const action = ev.target && ev.target.closest ? ev.target.closest('[data-af-sync-action]') : null;
            if (action && scope.contains(action)) {
                ev.preventDefault();
                if (action.getAttribute('data-af-sync-action') === 'fix' && !afSyncCardOf(action)) {
                    afSyncRowFix(action, scope);
                } else {
                    afSyncHandleAction(action, scope, reload);
                }
                return;
            }
        });
        scope.addEventListener('change', function (ev) {
            const sel = ev.target && ev.target.classList && ev.target.classList.contains('af-sync-media')
                ? ev.target
                : null;
            if (!sel) return;
            const card = afSyncCardOf(sel);
            if (!card) return;
            const parts = (sel.value || '').split('|');
            card.setAttribute('data-item-id', parts[0] || '');
            card.setAttribute('data-media-source-id', parts[1] || '');
            card.setAttribute('data-episode-key', parts[2] || '');
        });
    }

    // ---- Dashboard inner tabs (lazy-loaded sub-pages) ----
    // One stripped /AngelFin document per session; each tab renders its own
    // cards on FIRST activation and shows the cached nodes afterwards.
    let dashDoc = null;   // cached stripped /AngelFin document
    let dashFetch = null; // in-flight /AngelFin fetch promise

    function fetchDashDoc() {
        if (dashDoc) return Promise.resolve(dashDoc);
        if (!dashFetch) {
            dashFetch = fetchDoc(dashFetchUrl())
                .then(function (doc) { dashDoc = doc; return doc; })
                .finally(function () { dashFetch = null; });
        }
        return dashFetch;
    }

    function dashEmbedOf(tab) {
        const panel = el('afTab-' + tab);
        return panel ? panel.querySelector('.af-embed') : null;
    }

    // Overview: the status pills plus a compact summary reusing the cards'
    // own header rows (icon + title + count) — no new data sources. Clicking
    // a summary row jumps to that tab (Generation → the Generate section).
    function renderDashOverview(doc, content) {
        const pills = el('afDashPills');
        if (pills) {
            pills.textContent = '';
            doc.querySelectorAll('.topbar .status-pill').forEach(function (p) {
                pills.appendChild(p.cloneNode(true));
            });
        }
        content.textContent = '';
        cardList(doc.querySelector('.content')).forEach(function (card) {
            const hd = card.querySelector('.card-hd');
            if (!hd) return;
            const row = hd.cloneNode(true);
            row.setAttribute('data-dash-tab', dashTabOfCard(card) || 'generation');
            content.appendChild(row);
        });
    }

    function renderDashCards(doc, content, tab) {
        content.textContent = '';
        cardList(doc.querySelector('.content')).forEach(function (card) {
            if (dashTabOfCard(card) !== tab) return;
            content.appendChild(card.cloneNode(true));
        });
        if (!content.firstElementChild) {
            content.innerHTML = '<p class="af-dash-note">Nothing to show here yet.</p>';
            return;
        }
        bindPicker(content);
        bindBrowse(content, function () { reloadDashTabs(tab); });
        bindForms(content, function () { reloadDashTabs(tab); });
        bindPager(content, tab);
        bindFilterSearch(content, tab);
        bindSync(content, function () { reloadDashTabs(tab); });
        bindWarnPromotion(content, function () { reloadDashTabs(tab); });
    }

    function afFormatMs(ms) {
        const totalSec = Math.max(0, Math.floor((ms || 0) / 1000));
        const h = Math.floor(totalSec / 3600);
        const m = Math.floor((totalSec % 3600) / 60);
        const s = totalSec % 60;
        return (h > 0 ? String(h).padStart(2, '0') + ':' : '')
            + String(m).padStart(2, '0') + ':' + String(s).padStart(2, '0');
    }

    let afEntryInspectorState = null;

    function afRenderEntryInspector(scope, reload) {
        const panel = scope.querySelector('#afWarnPanel');
        const st = afEntryInspectorState;
        if (!panel || !st) return;

        const filtered = st.entries.filter(function (e) {
            if (st.actionFilter !== 'all' && (e.recommendedAction || '').toLowerCase() !== st.actionFilter) return false;
            if (st.categoryFilter !== 'all' && (e.category || '') !== st.categoryFilter) return false;
            if (st.unreviewedOnly && e.reviewed) return false;
            return true;
        });

        const categories = [];
        st.entries.forEach(function (e) {
            if (e.category && categories.indexOf(e.category) < 0) categories.push(e.category);
        });
        categories.sort();

        const catOptions = '<option value="all"' + (st.categoryFilter === 'all' ? ' selected' : '') + '>All categories</option>'
            + categories.map(function (c) {
                return '<option value="' + afUserEscape(c) + '"' + (st.categoryFilter === c ? ' selected' : '') + '>' + afUserEscape(c) + '</option>';
            }).join('');

        const counts = st.counts || { mute: 0, skip: 0, warn: 0 };
        const rows = filtered.length === 0
            ? '<tr><td colspan="8" class="muted">No entries match the current filter.</td></tr>'
            : filtered.map(function (e) {
                const act = (e.recommendedAction || '').toLowerCase();
                const cls = act === 'warn' ? ' class="af-entry-row-warn"' : '';
                return '<tr' + cls + '>'
                    + '<td class="mono">' + afFormatMs(e.startMs) + '–' + afFormatMs(e.endMs) + '</td>'
                    + '<td>' + afUserEscape(e.category || '') + '</td>'
                    + '<td class="mono">' + afUserEscape(e.source || '-') + '</td>'
                    + '<td>' + String(e.severity || 1) + '</td>'
                    + '<td>' + afUserEscape(e.label || '') + '</td>'
                    + '<td><select data-af-entry-action data-entry-index="' + String(e.index) + '">'
                    + '<option value="warn"' + (act === 'warn' ? ' selected' : '') + '>warn</option>'
                    + '<option value="skip"' + (act === 'skip' ? ' selected' : '') + '>skip</option>'
                    + '<option value="mute"' + (act === 'mute' ? ' selected' : '') + '>mute</option>'
                    + '</select></td>'
                    + '<td style="text-align:center"><input type="checkbox" data-af-entry-reviewed data-entry-index="' + String(e.index) + '"' + (e.reviewed ? ' checked' : '') + '></td>'
                    + '<td><button type="button" class="btn btn-s btn-danger" data-af-entry-delete data-entry-index="' + String(e.index) + '">Delete</button></td>'
                    + '</tr>';
            }).join('');

        panel.innerHTML = '<div class="af-sync-card">'
            + '<div class="af-activity-head">'
            + '<h3>Entry Inspector: ' + afUserEscape(st.title || st.filterId) + (st.year ? ' (' + st.year + ')' : '') + '</h3>'
            + '<button type="button" class="btn btn-s" data-af-entries-close>Close</button>'
            + '</div>'
            + '<div class="af-entry-meta">'
            + '<span class="mono">' + afUserEscape(st.filterId) + '</span>'
            + (st.imdbId ? '<span>IMDb: ' + afUserEscape(st.imdbId) + '</span>' : '')
            + '<span>Audio: ' + afUserEscape(st.audioLanguage || 'unspecified') + '</span>'
            + '<span>Rev: ' + String(st.revision || 0) + '</span>'
            + '<span class="status-pill ok">mute: ' + String(counts.mute || 0) + '</span>'
            + '<span class="status-pill">skip: ' + String(counts.skip || 0) + '</span>'
            + '<span class="status-pill' + ((counts.warn || 0) > 0 ? ' warn' : '') + '">warn: ' + String(counts.warn || 0) + '</span>'
            + '</div>'
            + '<div class="af-help-banner"><strong>How actions work:</strong> <code>warn</code> = saved for review (won&rsquo;t mute/skip during playback) &middot; <code>skip</code> = jumps past the scene &middot; <code>mute</code> = silences audio. Changes save automatically with a <code>.bak</code> backup.</div>'
            + '<div class="af-entry-toolbar">'
            + '<select data-af-inspector-action>'
            + '<option value="all"' + (st.actionFilter === 'all' ? ' selected' : '') + '>All actions</option>'
            + '<option value="warn"' + (st.actionFilter === 'warn' ? ' selected' : '') + '>warn (review only)</option>'
            + '<option value="skip"' + (st.actionFilter === 'skip' ? ' selected' : '') + '>skip (jump over)</option>'
            + '<option value="mute"' + (st.actionFilter === 'mute' ? ' selected' : '') + '>mute (silence audio)</option>'
            + '</select>'
            + '<select data-af-inspector-category>' + catOptions + '</select>'
            + '<label class="check"><input type="checkbox" data-af-inspector-unreviewed' + (st.unreviewedOnly ? ' checked' : '') + '> Unreviewed only</label>'
            + '<span class="muted">Showing ' + String(filtered.length) + ' of ' + String(st.entries.length) + '</span>'
            + '</div>'
            + '<div class="af-entry-toolbar">'
            + '<button type="button" class="btn btn-p" data-af-bulk="promote-warn-to-skip">Promote all warn \u2192 skip</button>'
            + (st.hasBackup ? '<button type="button" class="btn btn-s" data-af-restore-backup>Restore .bak backup</button>' : '')
            + '<details class="af-inline-more"><summary>More bulk actions</summary><div class="af-inline-more-menu">'
            + '<button type="button" class="btn btn-s" data-af-bulk="demote-unreviewed-skip-to-warn">Demote unreviewed skip \u2192 warn</button>'
            + '<button type="button" class="btn btn-s" data-af-bulk="mark-all-reviewed">Mark all reviewed</button>'
            + '<button type="button" class="btn btn-s btn-danger" data-af-bulk="delete-unreviewed-vision">Delete unreviewed vision hits</button>'
            + '</div></details>'
            + '</div>'
            + '<div class="af-entry-table-wrap"><table>'
            + '<tr><th>Time</th><th>Category</th><th>Source</th><th>Sev</th><th>Label</th><th>Action</th><th>Reviewed</th><th>Delete</th></tr>'
            + rows + '</table></div>'
            + '</div>';
    }

    function afEntriesOpenPanel(scope, filterId, actionFilter, reload) {
        const panel = scope.querySelector('#afWarnPanel');
        if (!panel || !filterId) return;
        panel.innerHTML = "<div class='af-sync-card'><p class='muted'>Loading entries…</p></div>";
        afAngelFinFetch('/AngelFin/filters/entries?filterId=' + encodeURIComponent(filterId), {
            headers: { 'Accept': 'application/json' }
        }).then(function (res) {
            return res.json().then(function (body) { return { ok: res.ok, body: body }; });
        }).then(function (r) {
            if (!r.ok || !r.body || !r.body.ok) {
                throw new Error((r.body && r.body.error) || 'Failed to load entries.');
            }
            const d = r.body;
            afEntryInspectorState = {
                filterId: d.filterId,
                title: d.title,
                year: d.year,
                imdbId: d.imdbId,
                audioLanguage: d.audioLanguage,
                revision: d.revision,
                hasBackup: !!d.hasBackup,
                counts: d.counts || { mute: 0, skip: 0, warn: 0 },
                entries: d.entries || [],
                actionFilter: actionFilter || (afEntryInspectorState && afEntryInspectorState.filterId === d.filterId ? afEntryInspectorState.actionFilter : 'all'),
                categoryFilter: (afEntryInspectorState && afEntryInspectorState.filterId === d.filterId ? afEntryInspectorState.categoryFilter : 'all'),
                unreviewedOnly: (afEntryInspectorState && afEntryInspectorState.filterId === d.filterId ? afEntryInspectorState.unreviewedOnly : false)
            };
            afRenderEntryInspector(scope, reload);
        }).catch(function (err) {
            panel.innerHTML = "<div class='af-sync-card'><p class='muted'>Error: " + afUserEscape(err && err.message ? err.message : err) + "</p></div>";
        });
    }

    function afWarnOpenPanel(scope, filterId, reload) {
        return afEntriesOpenPanel(scope, filterId, 'warn', reload);
    }

    function afPostFilterJson(url, payload) {
        return afAngelFinFetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify(payload)
        }).then(function (res) {
            return res.json().then(function (body) { return { ok: res.ok, body: body }; });
        }).then(function (r) {
            if (!r.ok || !r.body || !r.body.ok) {
                throw new Error((r.body && r.body.error) || 'Request failed.');
            }
            return r.body;
        });
    }

    function bindWarnPromotion(scope, reload) {
        if (!scope || scope.getAttribute('data-warn-bound') === '1') return;
        scope.setAttribute('data-warn-bound', '1');
        scope.addEventListener('change', function (ev) {
            if (!afEntryInspectorState) return;
            const actFilter = ev.target && ev.target.closest ? ev.target.closest('[data-af-inspector-action]') : null;
            if (actFilter) {
                afEntryInspectorState.actionFilter = actFilter.value;
                afRenderEntryInspector(scope, reload);
                return;
            }
            const catFilter = ev.target && ev.target.closest ? ev.target.closest('[data-af-inspector-category]') : null;
            if (catFilter) {
                afEntryInspectorState.categoryFilter = catFilter.value;
                afRenderEntryInspector(scope, reload);
                return;
            }
            const unrev = ev.target && ev.target.closest ? ev.target.closest('[data-af-inspector-unreviewed]') : null;
            if (unrev) {
                afEntryInspectorState.unreviewedOnly = !!unrev.checked;
                afRenderEntryInspector(scope, reload);
                return;
            }
            const rowAct = ev.target && ev.target.closest ? ev.target.closest('[data-af-entry-action]') : null;
            if (rowAct) {
                const idx = parseInt(rowAct.getAttribute('data-entry-index'), 10);
                const newAction = rowAct.value;
                afPostFilterJson('/AngelFin/filters/update-entry', {
                    filterId: afEntryInspectorState.filterId,
                    entryIndex: idx,
                    action: newAction
                }).then(function () {
                    afEntriesOpenPanel(scope, afEntryInspectorState.filterId, null, reload);
                }).catch(function (err) {
                    window.alert('Update failed: ' + (err && err.message ? err.message : err));
                });
                return;
            }
            const rowRev = ev.target && ev.target.closest ? ev.target.closest('[data-af-entry-reviewed]') : null;
            if (rowRev) {
                const idx = parseInt(rowRev.getAttribute('data-entry-index'), 10);
                afPostFilterJson('/AngelFin/filters/update-entry', {
                    filterId: afEntryInspectorState.filterId,
                    entryIndex: idx,
                    reviewed: !!rowRev.checked
                }).then(function () {
                    afEntriesOpenPanel(scope, afEntryInspectorState.filterId, null, reload);
                }).catch(function (err) {
                    window.alert('Update failed: ' + (err && err.message ? err.message : err));
                });
            }
        });
        scope.addEventListener('click', function (ev) {
            const closeBtn = ev.target && ev.target.closest ? ev.target.closest('[data-af-entries-close]') : null;
            if (closeBtn && scope.contains(closeBtn)) {
                ev.preventDefault();
                const panel = scope.querySelector('#afWarnPanel');
                if (panel) panel.innerHTML = '';
                afEntryInspectorState = null;
                return;
            }
            const entriesBtn = ev.target && ev.target.closest ? ev.target.closest('[data-af-entries-open]') : null;
            if (entriesBtn && scope.contains(entriesBtn)) {
                ev.preventDefault();
                afEntriesOpenPanel(scope, entriesBtn.getAttribute('data-filter-id') || '', 'all', reload);
                return;
            }
            const openBtn = ev.target && ev.target.closest ? ev.target.closest('[data-af-warn-open]') : null;
            if (openBtn && scope.contains(openBtn)) {
                ev.preventDefault();
                afWarnOpenPanel(scope, openBtn.getAttribute('data-filter-id') || '', reload);
                return;
            }
            const globalWarn = ev.target && ev.target.closest ? ev.target.closest('[data-af-promote-warn-global]') : null;
            if (globalWarn && scope.contains(globalWarn)) {
                ev.preventDefault();
                if (!window.confirm('Promote ALL warn entries across ALL local filters to skip and mark reviewed?')) return;
                globalWarn.disabled = true;
                afPostFilterJson('/AngelFin/filters/promote-all-warn', {})
                    .then(function () { if (reload) reload(); })
                    .catch(function (err) {
                        globalWarn.disabled = false;
                        window.alert('Global promote failed: ' + (err && err.message ? err.message : err));
                    });
                return;
            }
            const promoteAll = ev.target && ev.target.closest ? ev.target.closest('[data-af-promote-warn-all]') : null;
            if (promoteAll && scope.contains(promoteAll)) {
                ev.preventDefault();
                const filterId = promoteAll.getAttribute('data-filter-id') || '';
                if (!filterId || !window.confirm('Promote all warn entries in "' + filterId + '" to skip?')) return;
                promoteAll.disabled = true;
                afPostFilterJson('/AngelFin/filters/promote-warn', { filterId: filterId })
                    .then(function () { if (reload) reload(); })
                    .catch(function (err) {
                        promoteAll.disabled = false;
                        window.alert('Promote failed: ' + (err && err.message ? err.message : err));
                    });
                return;
            }
            const delEntry = ev.target && ev.target.closest ? ev.target.closest('[data-af-entry-delete]') : null;
            if (delEntry && scope.contains(delEntry) && afEntryInspectorState) {
                ev.preventDefault();
                const idx = parseInt(delEntry.getAttribute('data-entry-index'), 10);
                if (isNaN(idx) || !window.confirm('Delete this entry? A .bak backup is created automatically.')) return;
                delEntry.disabled = true;
                afPostFilterJson('/AngelFin/filters/delete-entry', { filterId: afEntryInspectorState.filterId, entryIndex: idx })
                    .then(function () { afEntriesOpenPanel(scope, afEntryInspectorState.filterId, null, reload); })
                    .catch(function (err) {
                        delEntry.disabled = false;
                        window.alert('Delete failed: ' + (err && err.message ? err.message : err));
                    });
                return;
            }
            const bulkBtn = ev.target && ev.target.closest ? ev.target.closest('[data-af-bulk]') : null;
            if (bulkBtn && scope.contains(bulkBtn) && afEntryInspectorState) {
                ev.preventDefault();
                const mode = bulkBtn.getAttribute('data-af-bulk') || '';
                if (mode === 'delete-unreviewed-vision' && !window.confirm('Delete all matching unreviewed vision entries?')) return;
                bulkBtn.disabled = true;
                afPostFilterJson('/AngelFin/filters/bulk-action', {
                    filterId: afEntryInspectorState.filterId,
                    mode: mode,
                    category: afEntryInspectorState.categoryFilter
                }).then(function () {
                    afEntriesOpenPanel(scope, afEntryInspectorState.filterId, null, reload);
                }).catch(function (err) {
                    bulkBtn.disabled = false;
                    window.alert('Bulk action failed: ' + (err && err.message ? err.message : err));
                });
                return;
            }
            const restoreBtn = ev.target && ev.target.closest ? ev.target.closest('[data-af-restore-backup]') : null;
            if (restoreBtn && scope.contains(restoreBtn) && afEntryInspectorState) {
                ev.preventDefault();
                if (!window.confirm('Restore "' + afEntryInspectorState.filterId + '" from its .bak backup?')) return;
                restoreBtn.disabled = true;
                afPostFilterJson('/AngelFin/filters/restore-backup', { filterId: afEntryInspectorState.filterId })
                    .then(function () {
                        afEntriesOpenPanel(scope, afEntryInspectorState.filterId, null, reload);
                        if (reload) reload();
                    })
                    .catch(function (err) {
                        restoreBtn.disabled = false;
                        window.alert('Restore failed: ' + (err && err.message ? err.message : err));
                    });
            }
        });
    }

    function renderActivityTab(content) {
        content.innerHTML = '<div class="af-sync-card"><p class="muted">Loading activity &amp; pending bindings…</p></div>';
        afAngelFinFetch('/AngelFin/activity', { headers: { 'Accept': 'application/json' } })
            .then(function (res) {
                return res.json().then(function (body) { return { ok: res.ok, body: body }; });
            })
            .then(function (r) {
                if (!r.ok || !r.body || !r.body.ok) {
                    throw new Error('Failed to load activity.');
                }
                const events = r.body.events || [];
                const pending = r.body.pendingBindings || [];
                const eventRows = events.length === 0
                    ? '<tr><td colspan="5" class="muted">No enforcement events recorded yet.</td></tr>'
                    : events.map(function (e) {
                        const ts = e.timestampUtc ? String(e.timestampUtc).replace('T', ' ').slice(0, 19) : '';
                        const pos = e.positionMs !== null && e.positionMs !== undefined ? afFormatMs(e.positionMs) : '-';
                        return '<tr>'
                            + '<td class="mono">' + afUserEscape(ts) + '</td>'
                            + '<td><span class="status-pill' + (e.reportOnly ? ' warn' : ' ok') + '">' + afUserEscape(e.eventType || '') + '</span></td>'
                            + '<td>' + afUserEscape(e.itemTitle || '') + '</td>'
                            + '<td class="mono">' + pos + '</td>'
                            + '<td>' + (e.reportOnly ? 'report-only' : 'enforced') + '</td>'
                            + '</tr>';
                    }).join('');
                const bindingRows = pending.length === 0
                    ? '<p class="muted">No pending unconfirmed bindings.</p>'
                    : '<table><tr><th>Item ID</th><th>TMDB / IMDb</th><th>Runtime</th><th>Action</th></tr>'
                    + pending.map(function (b) {
                        const firstFilter = (b.revisions && b.revisions[0] && b.revisions[0].filterId) || '';
                        return '<tr>'
                            + '<td class="mono">' + afUserEscape(b.itemId || '') + '</td>'
                            + '<td>' + afUserEscape((b.detectedTmdbId || '-') + ' / ' + (b.detectedImdbId || '-')) + '</td>'
                            + '<td class="mono">' + (b.detectedRuntimeMs ? afFormatMs(b.detectedRuntimeMs) : '-') + '</td>'
                            + '<td>'
                            + '<button type="button" class="btn btn-p" data-af-binding-decision="accept" data-item-id="' + afUserEscape(b.itemId || '') + '" data-filter-id="' + afUserEscape(firstFilter) + '">Accept</button> '
                            + '<button type="button" class="btn btn-s btn-danger" data-af-binding-decision="reject" data-item-id="' + afUserEscape(b.itemId || '') + '" data-filter-id="' + afUserEscape(firstFilter) + '">Reject</button>'
                            + '</td></tr>';
                    }).join('') + '</table>';

                content.innerHTML =
                    '<div class="card"><div class="card-hd"><h2>Pending Bindings</h2><span class="count">' + String(pending.length) + '</span></div>'
                    + '<div class="card-bd">' + bindingRows + '</div></div>'
                    + '<div class="card"><div class="card-hd"><h2>Enforcement Activity</h2><span class="count">' + String(events.length) + '</span></div>'
                    + '<div class="card-bd">'
                    + '<div class="af-activity-head"><span class="muted">Recent MUTE / UNMUTE / SKIP events</span>'
                    + '<button type="button" class="btn btn-s" data-af-activity-refresh>Refresh</button></div>'
                    + '<table><tr><th>Time (UTC)</th><th>Event</th><th>Title</th><th>Position</th><th>Mode</th></tr>' + eventRows + '</table>'
                    + '</div></div>';

                if (content.getAttribute('data-activity-bound') !== '1') {
                    content.setAttribute('data-activity-bound', '1');
                    content.addEventListener('click', function (ev) {
                        const refresh = ev.target && ev.target.closest ? ev.target.closest('[data-af-activity-refresh]') : null;
                        if (refresh) {
                            ev.preventDefault();
                            renderActivityTab(content);
                            return;
                        }
                        const dec = ev.target && ev.target.closest ? ev.target.closest('[data-af-binding-decision]') : null;
                        if (dec) {
                            ev.preventDefault();
                            const act = dec.getAttribute('data-af-binding-decision');
                            const itemId = dec.getAttribute('data-item-id');
                            const filterId = dec.getAttribute('data-filter-id');
                            dec.disabled = true;
                            afAngelFinFetch('/AngelFin/bindings/' + act, {
                                method: 'POST',
                                headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
                                body: JSON.stringify({ itemId: itemId, filterId: filterId || null })
                            }).then(function () {
                                renderActivityTab(content);
                            }).catch(function (err) {
                                dec.disabled = false;
                                window.alert('Binding action failed: ' + (err && err.message ? err.message : err));
                            });
                        }
                    });
                }
            })
            .catch(function (err) {
                content.innerHTML = '<div class="af-sync-card"><p class="muted">Error: ' + afUserEscape(err && err.message ? err.message : err) + '</p></div>';
            });
    }

    function renderDashTab(tab) {
        const content = dashEmbedOf(tab);
        if (!content || !document.body.contains(content)) return Promise.resolve();
        if (tab === 'activity') {
            renderActivityTab(content);
            return Promise.resolve();
        }
        if (content.getAttribute('data-loaded') === '1') return Promise.resolve();
        if (content.getAttribute('data-loading') === '1') return Promise.resolve();
        content.setAttribute('data-loading', '1');
        return fetchDashDoc()
            .then(function (doc) {
                if (!document.body.contains(content)) return;
                if (tab === 'overview') renderDashOverview(doc, content);
                else renderDashCards(doc, content, tab);
                content.setAttribute('data-loaded', '1');
            })
            .catch(function (err) {
                content.textContent = '';
                showNote(content, 'Failed to load the AngelFin dashboard content: '
                    + (err && err.message ? err.message : err));
            })
            .finally(function () { content.removeAttribute('data-loading'); });
    }

    // After an in-tab form post the server state changed: drop the cached
    // document, unmark every tab, and re-render the active one now — the
    // others reload lazily from the fresh document on reactivation.
    function reloadDashTabs(activeTab) {
        dashDoc = null;
        AF_DASH_TABS.forEach(function (tab) {
            const content = dashEmbedOf(tab);
            if (content) content.removeAttribute('data-loaded');
        });
        renderDashTab(activeTab || 'overview');
    }

    function selectDashTab(name) {
        const bar = el('afDashTabs');
        if (!bar) return;
        bar.querySelectorAll('button[data-tab]').forEach(function (btn) {
            const active = btn.getAttribute('data-tab') === name;
            btn.classList.toggle('active', active);
            btn.setAttribute('aria-selected', active ? 'true' : 'false');
        });
        const section = el('afSec-dashboard');
        if (section) {
            section.querySelectorAll('[data-tab-panel]').forEach(function (panel) {
                panel.classList.toggle('active', panel.getAttribute('data-tab-panel') === name);
            });
        }
        renderDashTab(name);
        if (name === 'generation') pollGenerationLive();
    }

    function bindDashTabs() {
        const bar = el('afDashTabs');
        if (!bar) return;
        bar.addEventListener('click', function (ev) {
            const btn = ev.target.closest('button[data-tab]');
            if (btn) selectDashTab(btn.getAttribute('data-tab'));
        });
        // Overview summary rows double as jump links to their tab.
        const summary = el('afDashContent');
        if (summary) summary.addEventListener('click', function (ev) {
            const row = ev.target.closest('[data-dash-tab]');
            if (!row) return;
            const tab = row.getAttribute('data-dash-tab');
            selectDashTab(tab);
        });
    }

    function startEmbeds() {
        const dash = el('afDashTabs');
        // Locked pages never fetch dashboard content or start the queue poll.
        if (!dash || !afConnectionOk) return;
        // The Dashboard opens on Overview; the other tabs lazy-load on first
        // activation. The 15s poll refreshes the Generation tab's queue part
        // (never the picker) once that tab has been loaded.
        renderDashTab('overview');
        if (!pollTimer) pollTimer = setInterval(refreshQueues, AF_QUEUE_POLL_MS);
        livePollStopped = false;
        pollGenerationLive();
    }

    view.addEventListener('viewshow', function () {
        bindNav();
        bindDashTabs();
        bindSearch();
        bindDirtyTracking();
        bindSave();
        bindUsers();
        bindConnectionTests();
        bindGeneration();
        bindSyncSettings();
        startEmbeds();
        // Fail-closed: land on Connection until the registry probe passes.
        selectSection(afConnectionOk ? 'dashboard' : 'connection');
        loadConfig();
        loadUsers();
        loadGeneration();
        loadSyncSettings();
    });

    view.addEventListener('viewhide', function () {
        stopPolling();
    });
}
