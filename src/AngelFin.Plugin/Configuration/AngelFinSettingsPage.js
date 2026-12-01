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

    view.addEventListener('viewshow', function () {
        bindNav();
        bindSearch();
        bindDirtyTracking();
        bindSave();
        selectSection('connection');
        loadConfig();
    });
}
