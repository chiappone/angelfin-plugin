const AngelFinSettingsConfig = { pluginUniqueId: 'b7f2c2f8-9d84-4a3e-8f6c-1e5a0d7c9b10' };

export default function (view, params) {
    const fields = ['StudioBaseUrl', 'RegistryBaseUrl', 'DeviceToken', 'DeviceTokenScope', 'EnablePlaybackEnforcement',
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

    function loadConfig() {
        window.ApiClient.getPluginConfiguration(AngelFinSettingsConfig.pluginUniqueId).then(function (config) {
            fields.forEach(function (f) {
                const input = el(f);
                if (!input) return;
                if (input.type === 'checkbox') { input.checked = !!config[f]; }
                else { input.value = config[f] !== undefined && config[f] !== null ? config[f] : ''; }
            });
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
            '<select class="af-user-mode" data-u-mode>' +
            '<option value="inherit"' + (mode === 'inherit' ? ' selected' : '') + '>mode: inherit (server default)</option>' +
            '<option value="enforce"' + (mode === 'enforce' ? ' selected' : '') + '>mode: enforce</option>' +
            '<option value="notify"' + (mode === 'notify' ? ' selected' : '') + '>mode: notify</option>' +
            '<option value="report-only"' + (mode === 'report-only' ? ' selected' : '') + '>mode: report-only</option>' +
            '</select>' +
            '<div class="af-user-cats">' + catRows + '</div>' +
            '<label>Severity floor (0–5) ' +
            '<input class="af-user-grace" type="number" min="0" max="5" data-u-sev value="' + afUserEscape(p.minSeverity !== undefined && p.minSeverity !== null ? p.minSeverity : 1) + '"></label>' +
            '<label>Seek grace ms (empty = inherit) ' +
            '<input class="af-user-grace" type="number" min="0" data-u-grace value="' + afUserEscape(grace) + '"></label>' +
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

    // ---- Generation section (PLG-108) ----
    // Generation settings are NOT PluginConfiguration: they live in
    // data/angelfin/generation-config.json behind /AngelFin/generation-config
    // and save through their own section save bar (Users-section pattern).
    const AF_GEN_CATEGORIES = ['language', 'sexNudity', 'violence', 'substances', 'misc'];
    const AF_GEN_CONFIG_KEY = {
        GenerationEnabled: 'generationEnabled',
        LlmEndpointUrl: 'llmEndpointUrl',
        LlmModel: 'llmModel',
        LlmModelAutoDetect: 'llmModelAutoDetect',
        VisionConfirmEnabled: 'visionConfirmEnabled',
        VisionSweepEnabled: 'visionSweepEnabled',
        SubtitleFallbackEnabled: 'subtitleFallbackEnabled',
        ExternalInferenceConsent: 'externalInferenceConsent'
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
        const consent = el('ExternalInferenceConsent').checked;
        const endpoint = el('LlmEndpointUrl').value.trim();
        const model = el('LlmModel').value.trim();
        let cls = '', msg;
        if (!enabled) {
            msg = 'Generation is off — nothing is sent to any LLM endpoint.';
        } else if (!consent) {
            cls = 'err';
            msg = 'Not ready — grant external-inference consent below before enabling generation.';
        } else if (!endpoint) {
            cls = 'err';
            msg = 'Not ready — configure an LLM endpoint URL (or turn generation off).';
        } else {
            cls = 'ok';
            msg = 'Ready — drafts will be generated via ' + endpoint +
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
        window.fetch('/AngelFin/generation-config/models', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify({ baseUrl: endpoint })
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
        window.fetch('/AngelFin/generation-config', { headers: { 'Accept': 'application/json' } })
            .then(function (res) { if (!res.ok) throw new Error('HTTP ' + res.status); return res.json(); })
            .then(function (config) {
                Object.keys(AF_GEN_CONFIG_KEY).forEach(function (f) {
                    const input = el(f);
                    if (!input) return;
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
        window.fetch('/AngelFin/generation-config', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },
            body: JSON.stringify({
                generationEnabled: el('GenerationEnabled').checked,
                externalInferenceConsent: el('ExternalInferenceConsent').checked,
                llmEndpointUrl: el('LlmEndpointUrl').value.trim(),
                llmModel: el('LlmModel').value.trim(),
                llmModelAutoDetect: el('LlmModelAutoDetect').checked,
                visionConfirmEnabled: el('VisionConfirmEnabled').checked,
                visionSweepEnabled: el('VisionSweepEnabled').checked,
                subtitleFallbackEnabled: el('SubtitleFallbackEnabled').checked,
                categoryScope: scope
            })
        }).then(function (res) {
            return res.json().then(function (body) { return { ok: res.ok, body: body }; });
        }).then(function (r) {
            if (!r.ok) {
                throw new Error(r.body && r.body.error ? r.body.error : 'Save failed (HTTP error).');
            }
            genServerReady = !!genKey(r.body, 'llmGenerationReady');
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
        section.querySelectorAll('input[type="checkbox"], input[type="text"]').forEach(function (input) {
            input.addEventListener('input', function () { genMarkDirty(); refreshGenReady(); });
            input.addEventListener('change', function () { genMarkDirty(); refreshGenReady(); });
        });
        const probeBtn = el('afGenProbeBtn');
        if (probeBtn) probeBtn.addEventListener('click', probeGenModels);
        const saveBtn = el('afGenSaveBtn');
        if (saveBtn) saveBtn.addEventListener('click', saveGeneration);
    }

    view.addEventListener('viewshow', function () {
        bindNav();
        bindSearch();
        bindDirtyTracking();
        bindSave();
        bindUsers();
        bindConnectionTests();
        bindGeneration();
        selectSection('connection');
        loadConfig();
        loadUsers();
        loadGeneration();
    });
}
