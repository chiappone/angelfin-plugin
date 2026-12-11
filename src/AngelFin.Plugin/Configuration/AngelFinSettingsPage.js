const AngelFinSettingsConfig = { pluginUniqueId: 'b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10' };

export default function (view, params) {
    const fields = ['StudioBaseUrl', 'RegistryBaseUrl', 'DeviceToken', 'EnablePlaybackEnforcement',
        'EnforcementMode', 'ClaimSessions', 'MuteLeadMs', 'MuteTailMs', 'SkipLeadMs', 'SkipLandingMs',
        'ClusterSkipGapMs', 'UserSeekGraceMs', 'SeekStrategy', 'SeekHttpBaseUrl', 'JellyfinApiKey',
        'EnableLanguage', 'EnableSexNudity', 'EnableViolence', 'EnableSubstances', 'EnableMisc'];

    function el(id) { return view.querySelector('#' + id); }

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
    }

    function bindNav() {
        const nav = el('afNav');
        if (!nav) return;
        nav.addEventListener('click', function (ev) {
            const btn = ev.target.closest('button[data-section]');
            if (!btn) return;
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
                const match = sec.textContent.toLowerCase().indexOf(q) !== -1;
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

    // Server-wide default mode, resolved for per-user "inherit" display.
    let serverDefaultOn = true;

    function loadConfig() {
        window.ApiClient.getPluginConfiguration(AngelFinSettingsConfig.pluginUniqueId).then(function (config) {
            fields.forEach(function (f) {
                const input = el(f);
                if (!input) return;
                if (input.type === 'checkbox') { input.checked = !!config[f]; }
                else { input.value = config[f] !== undefined && config[f] !== null ? config[f] : ''; }
            });
            // Legacy stored value: notify behaved as report-only and is no
            // longer offered — display it as Off rather than a blank select.
            const modeSel = el('EnforcementMode');
            if (modeSel && ['enforce', 'report-only'].indexOf(modeSel.value) === -1) {
                modeSel.value = 'report-only';
            }
            serverDefaultOn = modeSel ? modeSel.value !== 'report-only' : true;
            snapshot();
            refreshDirty();
        }).catch(function () {
            setStatus('Failed to load plugin configuration', 'err');
        });
    }

    function bindSave() {
        el('AfCfgForm').addEventListener('submit', function (ev) {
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
            }, function (err) {
                setStatus('Save failed: ' + (err && err.message ? err.message : err), 'err');
            });
        });
    }

    // ---- Users section: per-user enforcement preferences ----
    const AF_USER_CATEGORIES = ['language', 'sexNudity', 'violence', 'substances', 'misc'];
    // Per-user filtering toggle: ON = execute mute/skip (enforce), OFF = log
    // only (report-only). "notify" (legacy, behaved as report-only) maps to
    // OFF; null/inherit resolves to the server-wide default.
    function afUserModeToToggle(mode) {
        if (mode === null || mode === undefined || mode === '') return serverDefaultOn;
        if (mode === 0 || mode === 'enforce' || mode === 'Enforce') return true;
        return false; // notify, report-only, anything else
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
        const filteringOn = afUserModeToToggle(p.mode);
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
            '<div class="af-user-filter"><label>' +
            '<input type="checkbox" data-u-filter' + (filteringOn ? ' checked' : '') + '> Filtering</label>' +
            '<span class="field-hint">Off = never mute or skip for this user (actions are logged only)</span></div>' +
            '<div class="af-user-cats' + (filteringOn ? '' : ' af-cats-off') + '">' + catRows + '</div>' +
            '<label>Severity floor (0–5) ' +
            '<input class="af-user-grace" type="number" min="0" max="5" data-u-sev value="' + afUserEscape(p.minSeverity !== undefined && p.minSeverity !== null ? p.minSeverity : 1) + '"></label>' +
            '<label>Seek grace ms (empty = inherit) ' +
            '<input class="af-user-grace" type="number" min="0" data-u-grace value="' + afUserEscape(grace) + '"></label>' +
            '</div>';
        const filterToggle = card.querySelector('[data-u-filter]');
        const catsBox = card.querySelector('.af-user-cats');
        filterToggle.addEventListener('change', function () {
            catsBox.classList.toggle('af-cats-off', !filterToggle.checked);
        });
        card.querySelectorAll('input, select').forEach(function (input) {
            input.addEventListener('input', usersDirty);
            input.addEventListener('change', usersDirty);
        });
        return card;
    }

    function collectUserCard(card) {
        const body = new URLSearchParams();
        body.set('userId', card.getAttribute('data-u-id'));
        const on = card.querySelector('[data-u-filter]').checked;
        body.set('mode', on ? 'enforce' : 'report-only');
        AF_USER_CATEGORIES.forEach(function (cat) {
            const check = card.querySelector('[data-u-cat="' + cat + '"]');
            if (check && check.checked) body.set(cat, 'on');
            const ovr = card.querySelector('[data-u-ovr="' + cat + '"]');
            if (ovr) body.set('ovr_' + cat, ovr.value);
        });
        const sev = card.querySelector('[data-u-sev]');
        if (sev && sev.value !== '') body.set('minSeverity', String(parseInt(sev.value, 10)));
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
        window.fetch('/AngelFin/users', { headers: { 'Accept': 'application/json' } })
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
                    return window.fetch('/AngelFin/prefs/' + encodeURIComponent(user.id), { headers: { 'Accept': 'application/json' } })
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
            return window.fetch('/AngelFin/prefs/save', { method: 'POST', body: collectUserCard(card) })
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
                const input = el(btn.getAttribute('data-test-input'));
                const baseUrl = input ? input.value.trim() : '';
                if (!baseUrl) {
                    setTestStatus(target, 'Enter a base URL first.', 'err');
                    return;
                }
                const credField = AF_TEST_CREDENTIAL_FIELD[target];
                const credInput = credField ? el(credField) : null;
                const credential = credInput ? credInput.value : '';
                btn.disabled = true;
                setTestStatus(target, 'Testing…', '');
                window.fetch('/AngelFin/test-connection', {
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
                }).catch(function (err) {
                    setTestStatus(target, 'Test request failed: ' + (err && err.message ? err.message : err), 'err');
                }).finally(function () {
                    btn.disabled = false;
                });
            });
        });
    }

    view.addEventListener('viewshow', function () {
        bindNav();
        bindSearch();
        bindDirtyTracking();
        bindSave();
        bindUsers();
        bindConnectionTests();
        selectSection('connection');
        loadConfig();
        loadUsers();
    });
}
