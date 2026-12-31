const state = {
  connected: false,
  workspaces: [],
  clips: [],
  selectedClips: new Set(),
  files: [],
  selectedFiles: new Set(),
  fileFilter: 'all',
  currentSubdir: '',
  lastJobRunning: false,
  mcpInfo: null,
  browserLoginAvailable: true,
  browserOpen: false,
  browserPollTimer: null,
};

const $ = (id) => document.getElementById(id);

function showToast(msg) {
  const el = $('toast');
  el.textContent = msg;
  el.classList.remove('hidden');
  clearTimeout(showToast._t);
  showToast._t = setTimeout(() => el.classList.add('hidden'), 3200);
}

function fmtDur(s) {
  const n = Math.floor(s || 0);
  if (n <= 0) return '–:–';
  return `${Math.floor(n / 60)}:${String(n % 60).padStart(2, '0')}`;
}

function fmtSize(b) {
  if (b >= 1_000_000) return `${(b / 1_000_000).toFixed(1)} Mo`;
  if (b >= 1_000) return `${Math.round(b / 1_000)} Ko`;
  return `${b} o`;
}

function esc(str) {
  return String(str ?? '').replace(/[&<>"']/g, (c) => ({ '&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;' }[c]));
}

async function api(url, opts = {}) {
  const res = await fetch(url, {
    headers: { 'Content-Type': 'application/json', ...(opts.headers || {}) },
    ...opts,
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
  return data;
}

function setTheme(theme) {
  document.documentElement.dataset.theme = theme === 'light' ? 'light' : 'dark';
  $('btnThemeToggle').textContent = theme === 'light' ? '☾' : '☀';
}

function updatePatternPreview() {
  const v = $('patternSelect').value;
  $('patternPreview').textContent = v === 'title'
    ? 'Aperçu : Midnight Echo.mp3'
    : v === 'artist_title'
      ? 'Aperçu : MonArtiste - Midnight Echo.mp3'
      : 'Aperçu : Midnight Echo - MonArtiste.mp3';
}

// ---------- Tabs ----------
document.querySelectorAll('.tab').forEach((btn) => {
  btn.addEventListener('click', () => {
    const target = btn.dataset.tab;
    document.querySelectorAll('.tab').forEach((b) => b.classList.toggle('active', b === btn));
    document.querySelectorAll('.panel').forEach((p) => p.classList.toggle('active', p.id === `panel-${target}`));
    if (target === 'files') loadFiles();
    if (target === 'admin') { loadMcpInfo(); loadJobs(); }
  });
});

$('btnHeaderStatus').addEventListener('click', () => {
  document.querySelector('.tab[data-tab="admin"]').click();
});

$('btnThemeToggle').addEventListener('click', async () => {
  const next = document.documentElement.dataset.theme === 'light' ? 'dark' : 'light';
  setTheme(next);
  try { await api('/api/settings', { method: 'PUT', body: JSON.stringify({ theme: next }) }); } catch {}
});

// ---------- Status & Settings ----------
async function loadStatus() {
  try {
    const st = await api('/api/status');
    state.connected = st.connected;
    state.browserLoginAvailable = st.browserLoginAvailable !== false;
    $('versionPill').textContent = `v${st.version}`;
    $('exportFolderHeader').textContent = st.exportFolder;
    setTheme(st.theme);

    const dot = $('statusDot');
    dot.className = 'dot ' + (st.connected ? 'ok' : st.expired ? 'warn' : 'err');
    if (st.connected) {
      if (st.persistentAuth) {
        $('headerStatusText').textContent = st.remainingDays != null && st.remainingDays > 0
          ? `Connecté (auto · ${st.remainingDays}j)`
          : 'Connecté (auto)';
      } else {
        $('headerStatusText').textContent = st.tokenRemainingMinutes != null
          ? `Connecté (${st.tokenRemainingMinutes} min)`
          : 'Connecté';
      }
    } else {
      $('headerStatusText').textContent = st.expired ? 'Session expirée' : 'Non connecté';
    }

    if (st.connected) {
      const acct = st.accountLabel ? `${st.accountLabel} · ` : '';
      if (st.persistentAuth) {
        const daysPart = st.remainingDays != null && st.remainingDays > 0 ? ` (${st.remainingDays}j)` : '';
        const tokPart = st.tokenRemainingMinutes != null ? ` · Jeton actif : ${st.tokenRemainingMinutes} min` : '';
        $('adminSessionStatus').textContent = `${acct}Renouvellement auto actif${daysPart}${tokPart}`;
      } else {
        const tokPart = st.tokenRemainingMinutes != null ? ` · Jeton temporaire (${st.tokenRemainingMinutes} min) — reconnectez-vous via le navigateur pour activer le renouvellement auto` : '';
        $('adminSessionStatus').textContent = `${acct}Connecté à Suno${tokPart}`;
      }
    } else {
      $('adminSessionStatus').textContent = st.expired
        ? 'Session expirée — reconnectez-vous à Suno'
        : 'Aucune session Suno enregistrée';
    }

    $('btnRefreshSession').classList.toggle('hidden', !st.persistentAuth);
    $('browserLoginBlock').classList.toggle('hidden', !state.browserLoginAvailable);
    if (!state.browserLoginAvailable) $('manualCookieDetails').open = true;
    $('btnOpenBrowserLogin').textContent = st.connected
      ? (st.persistentAuth ? '🔐 Ouvrir le navigateur Suno' : '🔐 Activer la connexion permanente')
      : '🔐 Se connecter à Suno';

    $('btnLogout').disabled = !st.connected && !st.expired;
    $('patternSelect').value = st.namePattern || 'title_artist';
    $('deleteSourcesCheck').checked = !!st.deleteSourcesAfterConvert;
    $('defaultSubdirInput').value = st.defaultSubdir || '';
    if (!$('exportSubdirInput').value && st.defaultSubdir)
      $('exportSubdirInput').value = st.defaultSubdir;
    updatePatternPreview();

    $('tabFilesBtn').textContent = st.convertibleCount > 0 ? `Fichiers (${st.convertibleCount})` : 'Fichiers';
    renderJobBanner(st.currentJob);
    return st;
  } catch (e) {
    $('headerStatusText').textContent = 'Erreur';
    return null;
  }
}

// ---------- Library ----------
async function loadWorkspaces(refresh = false) {
  if (!state.connected) {
    $('libStatus').textContent = 'Non connecté — connectez votre compte Suno.';
    $('clipList').innerHTML = `
      <div class="empty-state">
        <p style="margin:0 0 14px">Connectez votre compte Suno (E-mail/Mot de passe, Google, Apple, Discord…) pour parcourir et exporter vos titres.</p>
        ${state.browserLoginAvailable
          ? `<button class="btn accent btn-lg" id="btnEmptyBrowserConnect">🔐 Se connecter à Suno</button>`
          : `<button class="btn accent" id="btnEmptyGoAdmin">Ouvrir Administration &amp; MCP</button>`}
      </div>`;
    $('btnEmptyBrowserConnect')?.addEventListener('click', () => openBrowserLogin(false));
    $('btnEmptyGoAdmin')?.addEventListener('click', () => document.querySelector('.tab[data-tab="admin"]').click());
    return;
  }
  $('libStatus').textContent = 'Chargement des espaces…';
  try {
    const ws = await api(`/api/workspaces?refresh=${refresh}`);
    state.workspaces = ws;
    const sel = $('workspaceSelect');
    const prev = sel.value;
    sel.innerHTML = `<option value="">Tous les espaces (${ws.length})</option>` +
      ws.map((w) => `<option value="${esc(w.id)}">${esc(w.name)} (${w.clipCount >= 0 ? w.clipCount : '…'})</option>`).join('');
    if (prev && ws.some((w) => w.id === prev)) sel.value = prev;
    else if (ws.length > 0) sel.value = ws[0].id;
    await loadClips(refresh);
  } catch (e) {
    $('libStatus').textContent = `Erreur : ${e.message}`;
  }
}

let clipsAbort = null;

async function loadClips(refresh = false) {
  if (!state.connected) return;
  if (clipsAbort) clipsAbort.abort();
  clipsAbort = new AbortController();
  const signal = clipsAbort.signal;

  const wsId = $('workspaceSelect').value;
  const q = $('searchInput').value.trim();
  const ws = state.workspaces.find((w) => w.id === wsId);
  $('libStatus').textContent = ws && ws.clipCount > 200
    ? `Chargement de ${ws.clipCount} pistes (anti-saturation Suno actif)…`
    : 'Chargement des pistes…';
  try {
    const params = new URLSearchParams({ limit: '500', refresh: String(refresh) });
    if (wsId) params.set('workspaceId', wsId);
    if (q) params.set('query', q);
    const clips = await api(`/api/clips?${params}`, { signal });
    state.clips = clips;
    $('libStatus').textContent = ws && ws.clipCount > clips.length && !q
      ? `${clips.length} piste(s) affichée(s) sur ${ws.clipCount} (utilisez la recherche pour filtrer tout l'espace)`
      : `${clips.length} piste(s) affichée(s)`;
    renderClips();
  } catch (e) {
    if (e.name === 'AbortError') return;
    $('libStatus').textContent = `Erreur : ${e.message}`;
  }
}

function renderClips() {
  const list = $('clipList');
  if (state.clips.length === 0) {
    list.innerHTML = `<div class="empty-state">Aucune piste trouvée.</div>`;
    updateExportButtons();
    return;
  }
  list.innerHTML = state.clips.map((c) => {
    const checked = state.selectedClips.has(c.id);
    const art = c.imageUrl
      ? `<img src="${esc(c.imageUrl)}" loading="lazy" alt="" onerror="this.remove()" />`
      : '♪';
    const sub = [c.artist, c.tags].filter(Boolean).join(' · ');
    const model = c.model ? `<span class="pill accent-pill">${esc(c.model)}</span>` : '';
    return `
      <div class="clip-row ${checked ? 'selected' : ''}" data-id="${esc(c.id)}">
        <input type="checkbox" class="clip-check" ${checked ? 'checked' : ''} />
        <div class="clip-art">${art}</div>
        <div class="row-main">
          <div class="row-title"><span>${esc(c.title)}</span>${model}</div>
          <div class="row-sub">${esc(sub)}</div>
        </div>
        <div class="row-actions">
          <button class="icon-btn btn-play-clip" title="Écouter un aperçu">▶</button>
          <button class="icon-btn btn-info-clip" title="Détails &amp; paroles">ℹ</button>
          <span class="duration">${fmtDur(c.duration)}</span>
        </div>
      </div>`;
  }).join('');

  list.querySelectorAll('.clip-row').forEach((row) => {
    const id = row.dataset.id;
    const clip = state.clips.find((c) => c.id === id);
    row.querySelector('.clip-check').addEventListener('change', (e) => {
      if (e.target.checked) state.selectedClips.add(id); else state.selectedClips.delete(id);
      row.classList.toggle('selected', e.target.checked);
      updateExportButtons();
    });
    row.querySelector('.btn-play-clip').addEventListener('click', () => {
      openPlayer(`/api/preview/${encodeURIComponent(id)}`, clip.title, clip.artist, clip.imageUrl);
    });
    row.querySelector('.btn-info-clip').addEventListener('click', () => showClipModal(id));
  });
  updateExportButtons();
}

function updateExportButtons() {
  const n = state.selectedClips.size;
  $('btnExportMp3').textContent = `Exporter en MP3 (${n})`;
  $('btnExportM4a').textContent = `M4A (${n})`;
  $('btnExportMp3').disabled = n === 0;
  $('btnExportM4a').disabled = n === 0;
}

$('workspaceSelect').addEventListener('change', () => loadClips(false));
let searchTimer;
$('searchInput').addEventListener('input', () => {
  clearTimeout(searchTimer);
  searchTimer = setTimeout(() => loadClips(false), 250);
});
$('btnReloadLib').addEventListener('click', () => loadWorkspaces(true));
$('btnSelectAllClips').addEventListener('click', () => {
  const all = state.clips.length > 0 && state.clips.every((c) => state.selectedClips.has(c.id));
  state.clips.forEach((c) => all ? state.selectedClips.delete(c.id) : state.selectedClips.add(c.id));
  renderClips();
});

async function triggerExport(convertToMp3) {
  const ids = [...state.selectedClips];
  if (ids.length === 0) return;
  const subdir = $('exportSubdirInput').value.trim() || null;
  try {
    await api('/api/jobs/export', {
      method: 'POST',
      body: JSON.stringify({ clipIds: ids, convertToMp3, subdir }),
    });
    state.selectedClips.clear();
    renderClips();
    showToast(convertToMp3 ? `Export + MP3 de ${ids.length} piste(s) lancé` : `Export M4A de ${ids.length} piste(s) lancé`);
    pollJobs();
  } catch (e) {
    showToast(`Erreur : ${e.message}`);
  }
}

$('btnExportMp3').addEventListener('click', () => triggerExport(true));
$('btnExportM4a').addEventListener('click', () => triggerExport(false));

async function showClipModal(id) {
  try {
    const c = await api(`/api/clips/${encodeURIComponent(id)}`);
    $('modalTitle').textContent = c.title;
    $('modalBody').innerHTML = `
      <div style="display:flex;gap:14px;align-items:center;margin-bottom:14px">
        <div class="clip-art" style="width:76px;height:76px;border-radius:14px">
          ${c.imageUrl ? `<img src="${esc(c.imageUrl)}" alt="" />` : '♪'}
        </div>
        <div>
          <div style="font-weight:700;font-size:1.05rem">${esc(c.title)}</div>
          <div class="muted small-text">${esc(c.artist)} ${c.model ? `· ${esc(c.model)}` : ''} · ${fmtDur(c.duration)} ${c.createdAt ? `· ${esc(c.createdAt.slice(0, 10))}` : ''}</div>
          ${c.tags ? `<div class="accent-text small-text" style="margin-top:4px">${esc(c.tags)}</div>` : ''}
        </div>
      </div>
      ${c.prompt ? `<div class="field-group"><label>Prompt</label><div class="lyrics-box">${esc(c.prompt)}</div></div>` : ''}
      ${c.lyrics ? `<div class="field-group"><label>Paroles</label><div class="lyrics-box">${esc(c.lyrics)}</div></div>` : '<div class="muted small-text">Aucune parole dans la fiche (elles seront recherchées via aligned_lyrics / page publique à l\'export).</div>'}
    `;
    $('modalActions').innerHTML = `
      <button class="btn" id="mPlay">▶ Écouter</button>
      <button class="btn accent" id="mExport">Exporter en MP3</button>
      <button class="btn" id="mClose">Fermer</button>
    `;
    $('mPlay').onclick = () => openPlayer(`/api/preview/${encodeURIComponent(c.id)}`, c.title, c.artist, c.imageUrl);
    $('mExport').onclick = async () => {
      closeModal();
      const subdir = $('exportSubdirInput').value.trim() || null;
      await api('/api/jobs/export', { method: 'POST', body: JSON.stringify({ clipIds: [c.id], convertToMp3: true, subdir }) });
      showToast(`Export MP3 de « ${c.title} » lancé`);
      pollJobs();
    };
    $('mClose').onclick = closeModal;
    $('modalBackdrop').classList.remove('hidden');
  } catch (e) {
    showToast(`Erreur : ${e.message}`);
  }
}

// ---------- Files ----------
async function loadFiles() {
  const subdir = $('subdirSelect').value;
  state.currentSubdir = subdir;
  try {
    const data = await api(`/api/files?subdir=${encodeURIComponent(subdir)}`);
    state.files = data.files;
    const sel = $('subdirSelect');
    const opts = [`<option value="">${esc(data.exportFolder)} (racine)</option>`]
      .concat((data.subdirs || []).map((d) => `<option value="${esc(d)}">${esc(data.exportFolder)}/${esc(d)}</option>`));
    sel.innerHTML = opts.join('');
    sel.value = subdir;

    const valid = new Set(state.files.map((f) => f.relativePath));
    state.selectedFiles.forEach((p) => { if (!valid.has(p)) state.selectedFiles.delete(p); });

    const totalSize = state.files.reduce((a, f) => a + f.size, 0);
    const srcCount = state.files.filter((f) => f.convertible).length;
    const mp3Count = state.files.filter((f) => f.extension === '.mp3').length;
    const lyrCount = state.files.filter((f) => f.extension === '.txt' || f.extension === '.lrc').length;

    $('filesStatus').textContent = `${state.files.length} fichier(s) · ${fmtSize(totalSize)}`;
    $('tabFilesBtn').textContent = srcCount > 0 ? `Fichiers (${srcCount})` : 'Fichiers';
    document.querySelector('[data-filter="all"]').textContent = `Tous (${state.files.length})`;
    document.querySelector('[data-filter="sources"]').textContent = `À convertir (${srcCount})`;
    document.querySelector('[data-filter="mp3"]').textContent = `MP3 (${mp3Count})`;
    document.querySelector('[data-filter="lyrics"]').textContent = `Paroles (${lyrCount})`;
    renderFiles();
  } catch (e) {
    $('filesStatus').textContent = `Erreur : ${e.message}`;
  }
}

function renderFiles() {
  const list = $('fileList');
  const filtered = state.files.filter((f) => {
    if (state.fileFilter === 'sources') return f.convertible;
    if (state.fileFilter === 'mp3') return f.extension === '.mp3';
    if (state.fileFilter === 'lyrics') return f.extension === '.txt' || f.extension === '.lrc';
    return true;
  });
  if (filtered.length === 0) {
    list.innerHTML = `<div class="empty-state">Aucun fichier dans ce dossier/filtre.</div>`;
    updateConvertButton();
    return;
  }
  list.innerHTML = filtered.map((f) => {
    const ext = f.extension.replace('.', '').toUpperCase();
    const cls = f.extension === '.mp3' ? 'ext-mp3' : f.convertible ? 'ext-src' : 'ext-txt';
    const checked = state.selectedFiles.has(f.relativePath);
    const playable = f.extension === '.mp3' || f.convertible;
    const isText = f.extension === '.txt' || f.extension === '.lrc';
    return `
      <div class="file-row ${checked ? 'selected' : ''}" data-path="${esc(f.relativePath)}">
        ${f.convertible ? `<input type="checkbox" class="file-check" ${checked ? 'checked' : ''} />` : `<span style="width:16px"></span>`}
        <div class="ext-badge ${cls}">${esc(ext)}</div>
        <div class="row-main">
          <div class="row-title">${esc(f.name)}</div>
          <div class="row-sub">${fmtSize(f.size)} · ${new Date(f.modifiedAt).toLocaleString('fr-FR')}</div>
        </div>
        <div class="row-actions">
          ${playable ? `<button class="icon-btn btn-play-file" title="Écouter">▶</button>` : ''}
          ${isText ? `<button class="btn small btn-view-file">Voir</button>` : ''}
          <a class="btn small" href="/api/files/stream?path=${encodeURIComponent(f.relativePath)}&download=true">Télécharger</a>
          <button class="icon-btn btn-del-file" title="Supprimer">✕</button>
        </div>
      </div>`;
  }).join('');

  list.querySelectorAll('.file-row').forEach((row) => {
    const rel = row.dataset.path;
    const f = state.files.find((x) => x.relativePath === rel);
    const chk = row.querySelector('.file-check');
    if (chk) {
      chk.addEventListener('change', (e) => {
        if (e.target.checked) state.selectedFiles.add(rel); else state.selectedFiles.delete(rel);
        row.classList.toggle('selected', e.target.checked);
        updateConvertButton();
      });
    }
    row.querySelector('.btn-play-file')?.addEventListener('click', () => {
      openPlayer(`/api/files/stream?path=${encodeURIComponent(rel)}`, f.name, f.extension.toUpperCase());
    });
    row.querySelector('.btn-view-file')?.addEventListener('click', () => showTextModal(rel));
    row.querySelector('.btn-del-file').addEventListener('click', async () => {
      if (!confirm(`Supprimer « ${f.name} » ?`)) return;
      try {
        await api(`/api/files?path=${encodeURIComponent(rel)}`, { method: 'DELETE' });
        showToast(`Supprimé : ${f.name}`);
        loadFiles();
      } catch (e) { showToast(`Erreur : ${e.message}`); }
    });
  });
  updateConvertButton();
}

function updateConvertButton() {
  const n = state.selectedFiles.size;
  $('btnConvertSelected').textContent = `Convertir en MP3 (${n})`;
  $('btnConvertSelected').disabled = n === 0;
}

$('subdirSelect').addEventListener('change', loadFiles);
$('btnRefreshFiles').addEventListener('click', loadFiles);
document.querySelectorAll('#fileFilterChips .chip').forEach((chip) => {
  chip.addEventListener('click', () => {
    state.fileFilter = chip.dataset.filter;
    document.querySelectorAll('#fileFilterChips .chip').forEach((c) => c.classList.toggle('active', c === chip));
    renderFiles();
  });
});
$('btnSelectAllFiles').addEventListener('click', () => {
  const conv = state.files.filter((f) => f.convertible);
  const all = conv.length > 0 && conv.every((f) => state.selectedFiles.has(f.relativePath));
  conv.forEach((f) => all ? state.selectedFiles.delete(f.relativePath) : state.selectedFiles.add(f.relativePath));
  renderFiles();
});
$('btnConvertSelected').addEventListener('click', async () => {
  const paths = [...state.selectedFiles];
  if (paths.length === 0) return;
  try {
    await api('/api/jobs/convert', { method: 'POST', body: JSON.stringify({ paths }) });
    state.selectedFiles.clear();
    renderFiles();
    showToast(`Conversion MP3 de ${paths.length} fichier(s) lancée`);
    pollJobs();
  } catch (e) { showToast(`Erreur : ${e.message}`); }
});

async function showTextModal(rel) {
  try {
    const data = await api(`/api/files/text?path=${encodeURIComponent(rel)}`);
    $('modalTitle').textContent = data.meta?.title || data.name;
    const sub = data.meta ? [data.meta.artist, data.meta.model, data.meta.tags].filter(Boolean).join(' · ') : '';
    const text = data.meta?.lyrics || data.raw;
    $('modalBody').innerHTML = `
      ${sub ? `<div class="muted small-text" style="margin-bottom:10px">${esc(sub)}</div>` : ''}
      <div class="lyrics-box">${esc(text)}</div>
    `;
    $('modalActions').innerHTML = `<button class="btn" id="mClose">Fermer</button>`;
    $('mClose').onclick = closeModal;
    $('modalBackdrop').classList.remove('hidden');
  } catch (e) { showToast(`Erreur : ${e.message}`); }
}

// ---------- Admin & MCP ----------
$('btnSaveSession').addEventListener('click', async () => {
  const cookie = $('cookieInput').value.trim();
  const fb = $('sessionFeedback');
  if (!cookie) return;
  fb.className = 'feedback';
  fb.textContent = 'Vérification auprès de Suno…';
  try {
    const res = await api('/api/session', { method: 'POST', body: JSON.stringify({ cookie }) });
    $('cookieInput').value = '';
    fb.className = 'feedback ok';
    fb.textContent = res.message;
    await loadStatus();
    await loadWorkspaces(true);
  } catch (e) {
    fb.className = 'feedback err';
    fb.textContent = e.message;
  }
});

$('btnRefreshSession').addEventListener('click', async () => {
  const btn = $('btnRefreshSession');
  btn.disabled = true;
  try {
    const res = await api('/api/session/refresh', { method: 'POST' });
    showToast(res.message || 'Session renouvelée ✔');
    await loadStatus();
  } catch (e) {
    showToast(`Erreur : ${e.message}`);
  } finally {
    btn.disabled = false;
  }
});

$('btnLogout').addEventListener('click', async () => {
  await api('/api/session', { method: 'DELETE' });
  state.workspaces = [];
  state.clips = [];
  await loadStatus();
  renderClips();
  showToast('Déconnecté de Suno');
});

$('patternSelect').addEventListener('change', updatePatternPreview);
$('btnSaveSettings').addEventListener('click', async () => {
  try {
    await api('/api/settings', {
      method: 'PUT',
      body: JSON.stringify({
        namePattern: $('patternSelect').value,
        deleteSourcesAfterConvert: $('deleteSourcesCheck').checked,
        defaultSubdir: $('defaultSubdirInput').value.trim(),
      }),
    });
    $('settingsFeedback').textContent = 'Enregistré ✔';
    setTimeout(() => $('settingsFeedback').textContent = '', 2500);
    await loadStatus();
  } catch (e) {
    $('settingsFeedback').textContent = e.message;
  }
});

async function loadMcpInfo() {
  try {
    const info = await api('/api/mcp/info');
    state.mcpInfo = info;
    $('mcpEndpoint').value = info.endpoint;
    $('mcpToken').value = info.token;
    $('btnRotateToken').disabled = !!info.tokenFromEnv;
    $('mcpToolCount').textContent = info.tools.length;
    $('hermesYaml').textContent =
`mcp_servers:
  suno_exporter:
    url: ${info.endpoint}
    headers:
      Authorization: Bearer ${info.token}
    timeout: 300
    connect_timeout: 30`;
    $('mcpToolsList').innerHTML = info.tools
      .map((t) => `<li><code>${esc(t.name)}</code> — ${esc(t.description)}</li>`)
      .join('');
  } catch {}
}

$('btnCopyEndpoint').onclick = () => { navigator.clipboard.writeText($('mcpEndpoint').value); showToast('Endpoint MCP copié'); };
$('btnCopyToken').onclick = () => { navigator.clipboard.writeText($('mcpToken').value); showToast('Jeton MCP copié'); };
$('btnCopyYaml').onclick = () => { navigator.clipboard.writeText($('hermesYaml').textContent); showToast('Configuration Hermès copiée'); };
$('btnToggleToken').onclick = () => {
  const i = $('mcpToken');
  i.type = i.type === 'password' ? 'text' : 'password';
  $('btnToggleToken').textContent = i.type === 'password' ? 'Voir' : 'Masquer';
};
$('btnRotateToken').onclick = async () => {
  if (!confirm('Régénérer le jeton MCP ? Les clients existants devront utiliser le nouveau jeton.')) return;
  try {
    await api('/api/mcp/rotate-token', { method: 'POST' });
    await loadMcpInfo();
    showToast('Nouveau jeton MCP généré');
  } catch (e) { showToast(e.message); }
};

// ---------- Jobs & Polling ----------
function renderJobBanner(job) {
  const banner = $('jobBanner');
  if (!job || !job.running) {
    banner.classList.add('hidden');
    if (state.lastJobRunning && job && !job.running) {
      state.lastJobRunning = false;
      showToast(job.message || 'Traitement terminé');
      loadFiles();
      loadJobs();
    }
    return;
  }
  state.lastJobRunning = true;
  banner.classList.remove('hidden');
  $('jobBannerMsg').textContent = job.message;
  $('jobBannerCount').textContent = job.total > 0 ? ` (${Math.min(job.current + 1, job.total)} / ${job.total})` : '';
  const pct = job.total > 0 ? Math.min(100, Math.round(((job.current + 1) / job.total) * 100)) : 20;
  $('jobProgressFill').style.width = `${pct}%`;
}

async function loadJobs() {
  try {
    const data = await api('/api/jobs');
    renderJobBanner(data.current);
    const box = $('jobsHistory');
    if (!data.history || data.history.length === 0) {
      box.innerHTML = '<div class="muted small-text">Aucune tâche récente.</div>';
      return;
    }
    box.innerHTML = data.history.map((j) => `
      <div class="history-item">
        <div style="display:flex;justify-content:space-between;gap:8px">
          <strong>${esc(j.message)}</strong>
          <span class="muted">${new Date(j.startedAt).toLocaleString('fr-FR')}</span>
        </div>
        ${j.outputFiles?.length ? `<div class="muted" style="margin-top:4px">Fichiers : ${j.outputFiles.map(esc).join(', ')}</div>` : ''}
        ${j.errors?.length ? `<div style="color:var(--danger-fg);margin-top:4px">Erreurs : ${j.errors.map(esc).join(' | ')}</div>` : ''}
      </div>`).join('');
  } catch {}
}

$('btnCancelJob').onclick = async () => {
  await api('/api/jobs/cancel', { method: 'POST' });
  showToast('Annulation demandée…');
};
$('btnRefreshJobs').onclick = loadJobs;

function pollJobs() {
  clearInterval(pollJobs._i);
  loadJobs();
  pollJobs._i = setInterval(async () => {
    try {
      const data = await api('/api/jobs');
      renderJobBanner(data.current);
    } catch {}
  }, 1500);
}

// ---------- Mini-Player & Modal ----------
function openPlayer(src, title, sub, imageUrl) {
  const mp = $('miniPlayer');
  $('miniTitle').textContent = title || 'Aperçu';
  $('miniSub').textContent = sub || '';
  $('miniArt').innerHTML = imageUrl ? `<img src="${esc(imageUrl)}" alt="" />` : '♪';
  const audio = $('audioPlayer');
  audio.src = src;
  audio.play().catch(() => {});
  mp.classList.remove('hidden');
}

$('btnClosePlayer').onclick = () => {
  const audio = $('audioPlayer');
  audio.pause();
  audio.removeAttribute('src');
  $('miniPlayer').classList.add('hidden');
};

function closeModal() { $('modalBackdrop').classList.add('hidden'); }
$('btnCloseModal').onclick = closeModal;
$('modalBackdrop').addEventListener('click', (e) => { if (e.target === $('modalBackdrop')) closeModal(); });

// ---------- Navigateur interactif (Login / Mot de passe & OAuth Google/Apple/Discord) ----------

function formatShortUrl(url) {
  if (!url) return '';
  try {
    const u = new URL(url);
    return u.hostname + (u.pathname && u.pathname !== '/' ? u.pathname.slice(0, 28) : '');
  } catch { return ''; }
}

async function openBrowserLogin(clearProfile = false) {
  const modal = $('browserModalBackdrop');
  const frame = $('browserVncFrame');
  const pill = $('browserStatusPill');
  const msg = $('browserStatusMsg');
  const urlText = $('browserUrlText');
  const fb = $('sessionFeedback');
  fb.classList.add('hidden');

  pill.textContent = 'Démarrage…';
  msg.textContent = clearProfile
    ? 'Réinitialisation du profil et ouverture du navigateur sécurisé…'
    : 'Ouverture du navigateur sécurisé sur suno.com…';
  urlText.textContent = '';
  $('browserPasteBar').classList.add('hidden');
  $('browserPasteInput').value = '';
  frame.src = 'about:blank';

  modal.classList.remove('hidden');
  state.browserOpen = true;

  try {
    const st = await api('/api/login-browser/start', {
      method: 'POST',
      body: JSON.stringify({ clearProfile }),
    });
    updateBrowserUi(st);
    frame.src = `/login-vnc.html?t=${Date.now()}`;
    startBrowserPoll();
  } catch (e) {
    pill.textContent = 'Erreur';
    msg.textContent = e.message;
    showToast(`Erreur navigateur : ${e.message}`);
  }
}

function updateBrowserUi(st) {
  const pill = $('browserStatusPill');
  const msg = $('browserStatusMsg');
  const urlText = $('browserUrlText');
  const labels = {
    starting: 'Démarrage…',
    ready: 'En attente de connexion',
    verifying: 'Vérification…',
    connected: 'Connecté ✔',
    error: 'Erreur',
    idle: 'Fermé',
  };
  pill.textContent = labels[st.state] || st.state;
  msg.textContent = st.message || '';
  urlText.textContent = formatShortUrl(st.currentUrl);
}

function startBrowserPoll() {
  clearInterval(state.browserPollTimer);
  state.browserPollTimer = setInterval(async () => {
    if (!state.browserOpen) {
      clearInterval(state.browserPollTimer);
      return;
    }
    try {
      const st = await api('/api/login-browser/status');
      updateBrowserUi(st);
      if (st.state === 'connected') {
        clearInterval(state.browserPollTimer);
        await closeBrowserLogin(false);
        const fb = $('sessionFeedback');
        fb.className = 'feedback ok';
        fb.textContent = 'Connecté à Suno avec succès ✔';
        showToast('Connecté à Suno ✔');
        await loadStatus();
        await loadWorkspaces(true);
        document.querySelector('.tab[data-tab="library"]').click();
      } else if (st.state === 'idle' || st.state === 'error') {
        clearInterval(state.browserPollTimer);
        if (st.state === 'error') showToast(st.message);
      }
    } catch {}
  }, 1000);
}

async function closeBrowserLogin(sendStop = true) {
  clearInterval(state.browserPollTimer);
  state.browserOpen = false;
  const frame = $('browserVncFrame');
  try { frame.contentWindow?.postMessage({ type: 'disconnect' }, location.origin); } catch {}
  frame.src = 'about:blank';
  $('browserModalBackdrop').classList.add('hidden');
  if (sendStop) {
    try { await api('/api/login-browser/stop', { method: 'POST' }); } catch {}
  }
}

$('btnOpenBrowserLogin').addEventListener('click', () => openBrowserLogin(false));
$('btnFreshBrowserLogin').addEventListener('click', () => openBrowserLogin(true));
$('btnCloseBrowserModal').addEventListener('click', () => closeBrowserLogin(true));
$('btnCancelBrowserModal').addEventListener('click', () => closeBrowserLogin(true));
$('btnBrowserSignInUrl').addEventListener('click', async () => {
  try {
    await api('/api/login-browser/signin', { method: 'POST' });
    $('browserVncFrame').contentWindow?.postMessage({ type: 'focus' }, location.origin);
  } catch {}
});
$('btnBrowserPasteToggle').addEventListener('click', () => {
  const bar = $('browserPasteBar');
  bar.classList.toggle('hidden');
  if (!bar.classList.contains('hidden')) $('browserPasteInput').focus();
});
$('btnTogglePasteMask').addEventListener('click', () => {
  const inp = $('browserPasteInput');
  inp.type = inp.type === 'password' ? 'text' : 'password';
  $('btnTogglePasteMask').textContent = inp.type === 'password' ? 'Voir' : 'Masquer';
});
$('btnSendPaste').addEventListener('click', () => {
  const inp = $('browserPasteInput');
  const text = inp.value;
  if (!text) return;
  $('browserVncFrame').contentWindow?.postMessage({ type: 'paste', text }, location.origin);
  inp.value = '';
  $('browserPasteBar').classList.add('hidden');
  showToast('Texte collé dans le champ actif');
});
$('browserPasteInput').addEventListener('keydown', (e) => {
  if (e.key === 'Enter') $('btnSendPaste').click();
});

window.addEventListener('beforeunload', () => {
  if (state.browserOpen) {
    try { navigator.sendBeacon('/api/login-browser/stop'); } catch {}
  }
});

// ---------- Boot ----------
(async function init() {
  const st = await loadStatus();
  await loadMcpInfo();
  await loadJobs();
  pollJobs();
  if (st?.connected) await loadWorkspaces(false);
  else document.querySelector('.tab[data-tab="admin"]').click();
})();
