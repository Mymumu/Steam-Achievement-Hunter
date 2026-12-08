(() => {
  'use strict';

  const t = (key, params) => (window.I18n ? window.I18n.t(key, params) : key);

  // --- C# WebView2 Bridge ---
  let reqSeq = 1;
  const pendingRequests = new Map();

  function invokeHost(action, payload = {}) {
    return new Promise((resolve, reject) => {
      const id = String(reqSeq++);
      pendingRequests.set(id, { resolve, reject });
      window.chrome.webview.postMessage({ id, action, payload });
    });
  }

  window.chrome.webview.addEventListener('message', (event) => {
    const msg = event.data;
    if (!msg) return;
    if (msg.type === 'response' && msg.id && pendingRequests.has(msg.id)) {
      const { resolve, reject } = pendingRequests.get(msg.id);
      pendingRequests.delete(msg.id);
      if (msg.ok) {
        resolve(msg.data);
      } else {
        const translated = translateHostError(msg.errorCode, msg.errorDetail, msg.error);
        reject(new Error(translated));
      }
    } else if (msg.type === 'event') {
      handleHostEvent(msg.event, msg.data);
    }
  });

  function translateHostError(code, detail, rawMessage) {
    if (code) {
      const key = `error.${code}`;
      const localized = t(key);
      if (localized !== key) {
        return detail ? `${localized} (${detail})` : localized;
      }
    }
    if (rawMessage && rawMessage.startsWith('ERR_')) {
      const key = `error.${rawMessage}`;
      const localized = t(key);
      if (localized !== key) return localized;
    }
    return rawMessage || 'Operation failed';
  }

  function translateSyncProgress(data) {
    if (!data) return '';
    if (data.code) {
      let code = String(data.code);
      let count = data.count;
      if (code.includes(':')) {
        const parts = code.split(':');
        code = parts[0];
        count = parts[1];
      }
      const key = `sync.code.${code}`;
      const localized = t(key, { count: count ?? '' });
      if (localized !== key) return localized;
    }
    return data.message || '';
  }

  // --- Application State ---
  const state = {
    isConnected: false,
    hasCloudAuth: false,
    authMode: 'local',
    profile: null,
    lastSyncUtc: '',
    cachePath: '',
    localAccounts: [],
    games: [],
    installedGames: [],
    isSyncing: false,
    theme: localStorage.getItem('sah_theme') === 'light' ? 'light' : 'dark',
    cloudBannerDismissed: localStorage.getItem('sah_dismiss_cloud_banner') === '1',
    pendingUninstallRescan: false,
    activeTab: 'tracker', // tracker | local
    returnTab: 'tracker',

    // Local Library UI filters
    localFilter: 'all', // all | incomplete | completed | unstarted
    localSort: 'recent',
    localSearch: '',

    // Library UI filters
    libraryFilter: 'all', // all | incomplete | completed | newdlc | almost | watchlist | installed | ignored
    sortBy: 'recent',
    searchQuery: '',
    hideNoAch: true,
    hideProfileLimited: false,
    viewMode: 'grid', // grid | list
    recentCollapsed: false,

    // Chunked rendering state for smooth large-library scrolling (1000+ games)
    filteredLibraryCache: [],
    renderedLibraryCount: 0,
    statsData: null,
    translatorConfig: null,

    // Game Detail UI state
    activeGame: null,
    activeAchievements: [],
    achLang: 'en', // ALWAYS resets to 'en' when opening a game!
    achFilter: 'all', // all | locked | unlocked | secret | rare
    achSort: 'lockedFirst',
    achSearch: '',
    showSecrets: true,
    revealedSecrets: new Set(),
    isLoadingAch: false,
    isTranslating: false
  };

  const $ = (id) => document.getElementById(id);

  function applyTheme(theme, notifyHost = true) {
    const normalized = theme === 'light' ? 'light' : 'dark';
    state.theme = normalized;
    document.documentElement.dataset.theme = normalized;
    localStorage.setItem('sah_theme', normalized);

    const icon = $('themeToggleIcon');
    const label = $('themeToggleLabel');
    if (icon && label) {
      if (normalized === 'dark') {
        icon.textContent = '☀️';
        label.textContent = t('theme.toLight');
      } else {
        icon.textContent = '🌙';
        label.textContent = t('theme.toDark');
      }
    }

    document.querySelectorAll('#themeSegment .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-theme-choice') === normalized);
    });

    if (notifyHost) {
      invokeHost('setTheme', { theme: normalized }).catch(() => {});
    }
  }

  function renderLanguageSelector() {
    const sel = $('settingsLanguageSelect');
    if (!sel || !window.I18n) return;
    sel.innerHTML = window.I18n.locales.map((loc) => {
      const label = loc.nativeName && loc.englishName && loc.nativeName !== loc.englishName
        ? `${loc.nativeName} (${loc.englishName})`
        : (loc.nativeName || loc.code);
      const customTag = loc.isCustom ? ' ★' : '';
      return `<option value="${esc(loc.code)}" ${loc.code === window.I18n.code ? 'selected' : ''}>${esc(label)}${customTag}</option>`;
    }).join('');
  }

  function refreshAllDynamicText() {
    applyTheme(state.theme, false);
    renderLanguageSelector();
    renderLocalAccountsOnLogin();
    renderProfileAndHeader();
    if (state.installedGames.length > 0) {
      $('loginLocalHintText').textContent = t('login.localHintText', { count: state.installedGames.length });
    }
    if (state.isConnected || state.games.length > 0) {
      renderLibraryAll();
      renderLocalLibraryAll();
    } else if (state.activeTab === 'local') {
      renderLocalLibraryAll();
    }
    if (state.activeGame) {
      updateLangButtonsUi();
      renderDetailHero();
      renderAchievementsList();
    }
    if (state.activeTab === 'stats' && state.statsData) {
      renderStatsView(state.statsData);
    }
  }

  // --- Utilities ---
  function esc(str) {
    if (str == null) return '';
    return String(str)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function showToast(message, type = 'info', durationMs = 3400) {
    const stack = $('toastStack');
    const el = document.createElement('div');
    el.className = `toast ${type}`;
    el.textContent = message;
    stack.appendChild(el);
    setTimeout(() => {
      el.style.opacity = '0';
      el.style.transform = 'translateY(6px)';
      el.style.transition = 'all 0.2s ease';
      setTimeout(() => el.remove(), 220);
    }, durationMs);
  }

  function formatPlaytime(minutes, compact = false) {
    if (minutes == null || Number.isNaN(Number(minutes)) || minutes < 0) return '';
    const m = Math.round(Number(minutes));
    if (m === 0) return t('time.lessThanMin');
    if (m < 60) return t('time.minutes', { m });
    const hours = Math.floor(m / 60);
    const remMin = m % 60;
    if (compact) {
      if (hours >= 100) return t('time.hours', { h: hours });
      const dec = (m / 60).toFixed(1).replace(/\.0$/, '');
      return t('time.hours', { h: dec });
    }
    return remMin > 0 ? t('time.hoursMins', { h: hours, m: remMin }) : t('time.hours', { h: hours });
  }

  function formatBytes(bytes) {
    if (!bytes || bytes <= 0) return '';
    const gb = bytes / (1024 * 1024 * 1024);
    if (gb >= 1) return `${gb.toFixed(gb >= 100 ? 0 : 1)} GB`;
    const mb = bytes / (1024 * 1024);
    return `${Math.round(mb)} MB`;
  }

  function formatRelativeTime(isoStr) {
    if (!isoStr) return t('time.unknown');
    const d = new Date(isoStr);
    if (Number.isNaN(d.getTime()) || d.getFullYear() < 1990) return t('time.unknown');
    const diffMs = Date.now() - d.getTime();
    const diffMin = Math.floor(diffMs / 60000);
    if (diffMin < 1) return t('time.justNow');
    if (diffMin < 60) return t('time.minsAgo', { n: diffMin });
    const diffHr = Math.floor(diffMin / 60);
    if (diffHr < 24) return t('time.hoursAgo', { n: diffHr });
    const diffDay = Math.floor(diffHr / 24);
    if (diffDay === 1) return t('time.yesterday');
    if (diffDay < 30) return t('time.daysAgo', { n: diffDay });
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    return `${y}/${m}/${day}`;
  }

  function formatDateTime(isoStr) {
    if (!isoStr) return '';
    const d = new Date(isoStr);
    if (Number.isNaN(d.getTime()) || d.getFullYear() < 1990) return '';
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    const hh = String(d.getHours()).padStart(2, '0');
    const mm = String(d.getMinutes()).padStart(2, '0');
    return `${y}/${m}/${day} ${hh}:${mm}`;
  }

  function isChineseUi() {
    return (window.I18n?.code || 'zh-CN').toLowerCase().startsWith('zh');
  }

  function getPrimaryGameTitle(g) {
    if (!isChineseUi()) {
      return g.nameEn && g.nameEn.trim() ? g.nameEn : (g.nameZh || `App ${g.appId}`);
    }
    return g.nameZh && g.nameZh.trim() ? g.nameZh : (g.nameEn || `App ${g.appId}`);
  }

  function getSecondaryGameTitle(g) {
    if (g.nameZh && g.nameEn && g.nameZh.trim().toLowerCase() !== g.nameEn.trim().toLowerCase()) {
      return isChineseUi() ? g.nameEn : g.nameZh;
    }
    return '';
  }

  function getSteamHeaderFallback(appId) {
    return `https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/${appId}/header.jpg`;
  }

  function getGameStatusInfo(g) {
    if (!g.hasAchievements || g.totalAchievements === 0) {
      return { text: t('badge.noAch'), cls: 'badge-incomplete', progressCls: '' };
    }
    if (g.lostCompletionAlert) {
      const extra = g.newAchievementsAddedSince100 > 0 ? ` +${g.newAchievementsAddedSince100}` : '';
      return { text: `${t('badge.newAch')}${extra}`, cls: 'badge-alert', progressCls: 'alert' };
    }
    if (g.isCompleted100) {
      return { text: t('badge.perfect'), cls: 'badge-complete', progressCls: 'complete' };
    }
    const remAch = Math.max(0, g.totalAchievements - g.currentAchievements);
    return { text: t('badge.remaining', { count: remAch }), cls: 'badge-incomplete', progressCls: '' };
  }

  function findInstalledMatchForGame(game) {
    if (!game || !state.installedGames.length) return null;
    return state.installedGames.find((loc) => loc.appId === game.appId) || null;
  }

  function findGameMatchForInstalled(loc) {
    if (!loc || !state.games.length) return null;
    return state.games.find((g) => g.appId === loc.appId) || null;
  }

  async function launchInstalledGame(appId, displayName) {
    if (!appId) return;
    try {
      await invokeHost('launchLocalGame', { appId });
      showToast(t('toast.launching', { name: displayName || appId }), 'success', 3000);
    } catch (err) {
      showToast(t('toast.launchFail', { err: err.message }), 'error', 5000);
    }
  }

  async function uninstallInstalledGame(appId, displayName) {
    if (!appId) return;
    const title = displayName || `App ${appId}`;
    if (!confirm(t('confirm.uninstall', { name: title }))) return;
    try {
      await invokeHost('uninstallLocalGame', { appId });
      state.pendingUninstallRescan = true;
      showToast(t('toast.uninstalling', { name: title }), 'success', 5500);
    } catch (err) {
      showToast(t('toast.uninstallFail', { err: err.message }), 'error', 5000);
    }
  }

  async function rescanLocalGamesQuiet() {
    try {
      const list = await invokeHost('scanLocalGames');
      if (Array.isArray(list)) {
        state.installedGames = list;
        renderLocalLibraryAll();
        updateFilterCounts();
        renderLibraryList();
      }
    } catch {}
  }

  // --- Custom Right-Click Context Menu ---
  function hideContextMenu() {
    const menu = $('gameContextMenu');
    if (menu) menu.classList.add('hidden');
  }

  function showGameContextMenu(e, appId) {
    const id = Number(appId);
    if (!id) return;
    e.preventDefault();

    const loc = state.installedGames.find((x) => x.appId === id) || null;
    const game = state.games.find((x) => x.appId === id) || null;
    const displayName = game ? getPrimaryGameTitle(game) : (loc?.displayName || `App ${id}`);

    const items = [];
    if (loc) {
      items.push(`<button class="ctx-item" data-ctx-action="launch" data-appid="${id}">${esc(t('ctx.launch'))}</button>`);
    }
    if (state.isConnected || game) {
      items.push(`<button class="ctx-item" data-ctx-action="achievements" data-appid="${id}">${esc(t('ctx.viewAch'))}</button>`);
    }
    if (loc && loc.installPath) {
      items.push(`<button class="ctx-item" data-ctx-action="folder" data-appid="${id}">${esc(t('ctx.openFolder'))}</button>`);
    }
    if (game) {
      const watchLabel = game.watchlistPinned ? t('ctx.watchRemove') : t('ctx.watchAdd');
      items.push(`<button class="ctx-item" data-ctx-action="watch" data-appid="${id}">${esc(watchLabel)}</button>`);
      const ignoreLabel = game.isIgnored ? t('ctx.ignoreRemove') : t('ctx.ignoreAdd');
      items.push(`<button class="ctx-item" data-ctx-action="ignore" data-appid="${id}">${esc(ignoreLabel)}</button>`);
    }
    items.push(`<button class="ctx-item" data-ctx-action="store" data-appid="${id}">${esc(t('ctx.storePage'))}</button>`);

    if (loc) {
      items.push('<div class="ctx-divider"></div>');
      items.push(`<button class="ctx-item danger" data-ctx-action="uninstall" data-appid="${id}">${esc(t('ctx.uninstall'))}</button>`);
    }

    const menu = $('gameContextMenu');
    menu.innerHTML = `<div class="ctx-header" title="${esc(displayName)}">${esc(displayName)}</div>${items.join('')}`;
    menu.dataset.gameName = displayName;
    menu.dataset.installPath = loc?.installPath || '';
    menu.classList.remove('hidden');

    // Keep menu fully inside viewport
    const mw = menu.offsetWidth || 220;
    const mh = menu.offsetHeight || 200;
    const x = Math.min(e.clientX, window.innerWidth - mw - 10);
    const y = Math.min(e.clientY, window.innerHeight - mh - 10);
    menu.style.left = `${Math.max(8, x)}px`;
    menu.style.top = `${Math.max(8, y)}px`;
  }

  // --- Host Event Handler ---
  function handleHostEvent(eventName, data) {
    if (eventName === 'syncProgress') {
      const msg = translateSyncProgress(data);
      if (msg) $('syncStatusText').textContent = msg;
    } else if (eventName === 'gameUpdated' && data?.appId) {
      const idx = state.games.findIndex((g) => g.appId === data.appId);
      if (idx >= 0) {
        state.games[idx] = data;
        if (state.activeGame && state.activeGame.appId === data.appId) {
          state.activeGame = data;
          renderDetailHero();
        }
        renderRecentSpotlight();
        updateHeaderStats();
        updateFilterCounts();
        renderLibraryList();
      }
    } else if (eventName === 'lostCompletionAlert' && data?.titles?.length) {
      showToast(t('toast.lostAlert', { count: data.titles.length, titles: data.titles.slice(0, 2).join(', ') }), 'error', 6000);
    }
  }

  // --- Bootstrap ---
  async function bootstrap() {
    try {
      await window.I18n.init(invokeHost);
      renderLanguageSelector();
      applyTheme(state.theme, false);

      const data = await invokeHost('bootstrap');
      applyBootstrapData(data);

      if (data.isConnected) {
        if (!data.games || data.games.length === 0) {
          await syncLibrary();
        } else {
          const ageMin = data.lastSyncUtc ? (Date.now() - new Date(data.lastSyncUtc).getTime()) / 60000 : 9999;
          if (ageMin > 15) {
            syncLibrary({ quiet: true });
          }
        }
      }
    } catch (err) {
      showToast(`Init failed: ${err.message}`, 'error', 5000);
      showLoginView();
    }
  }

  function applyBootstrapData(data) {
    state.isConnected = !!data.isConnected;
    state.hasCloudAuth = !!data.hasCloudAuth;
    state.authMode = data.authMode || 'local';
    state.profile = data.profile || null;
    state.lastSyncUtc = data.lastSyncUtc || '';
    state.cachePath = data.cachePath || '';
    state.localAccounts = Array.isArray(data.localAccounts) ? data.localAccounts : [];
    state.games = Array.isArray(data.games) ? data.games : [];
    if (Array.isArray(data.installedGames)) {
      state.installedGames = data.installedGames;
    }

    $('navLocalCount').textContent = String(state.installedGames.length);
    if (state.installedGames.length > 0) {
      $('loginLocalHintText').textContent = t('login.localHintText', { count: state.installedGames.length });
      $('loginLocalHint').classList.remove('hidden');
    } else {
      $('loginLocalHint').classList.add('hidden');
    }

    renderLocalAccountsOnLogin();
    renderSettingsLocalAccounts();

    if (data.authError) {
      showToast(translateHostError(null, null, data.authError), 'error', 5500);
    }

    if (state.isConnected || state.games.length > 0) {
      renderProfileAndHeader();
      renderLibraryAll();
      renderLocalLibraryAll();
      if (state.activeTab === 'local') showLocalGamesView();
      else showLibraryView();
    } else {
      if (state.activeTab === 'local') {
        renderLocalLibraryAll();
        showLocalGamesView();
      } else {
        showLoginView();
      }
    }
  }

  function renderLocalAccountsOnLogin() {
    const box = $('localAccountsBox');
    const list = $('localAccountsList');
    if (!state.localAccounts.length) {
      box.classList.add('hidden');
      return;
    }
    box.classList.remove('hidden');
    list.innerHTML = state.localAccounts.map((acc) => `
      <button class="local-account-btn" data-connect-local="${esc(acc.steamId64)}">
        <div style="text-align:left;">
          <div style="font-weight:700;font-size:13.5px;">🎮 ${esc(acc.personaName)} ${acc.isActiveProcess ? `<span class="auth-mini-tag">${esc(t('login.activeProcess'))}</span>` : ''}</div>
          <div style="font-size:11.5px;color:var(--text-muted);">SteamID64: ${esc(acc.steamId64)} ${acc.accountName ? `· ${esc(acc.accountName)}` : ''}</div>
        </div>
        <span class="btn btn-accent-soft btn-sm">${esc(t('login.quickConnect'))}</span>
      </button>
    `).join('');
  }

  function renderSettingsLocalAccounts() {
    const row = $('settingsLocalSwitchRow');
    const sel = $('settingsAccountSelect');
    if (state.localAccounts.length <= 1) {
      row.classList.add('hidden');
      return;
    }
    row.classList.remove('hidden');
    const currentId = state.profile?.steamId64 || '';
    sel.innerHTML = state.localAccounts.map((a) =>
      `<option value="${esc(a.steamId64)}" ${a.steamId64 === currentId ? 'selected' : ''}>${esc(a.personaName)} (${esc(a.accountName || a.steamId64)})</option>`
    ).join('');
  }

  function updateNavTabsUi() {
    document.querySelectorAll('#mainNavTabs .nav-tab').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-nav') === state.activeTab);
    });
  }

  function showLoginView() {
    state.activeTab = 'tracker';
    state.activeGame = null;
    updateNavTabsUi();
    $('loginView').classList.remove('hidden');
    $('libraryView').classList.add('hidden');
    $('localGamesView').classList.add('hidden');
    $('statsView').classList.add('hidden');
    $('detailView').classList.add('hidden');
    $('profilePill').classList.add('hidden');
    $('syncBtn').classList.add('hidden');
    $('settingsBtn').classList.remove('hidden');
    $('syncStatusText').textContent = '';
  }

  function showLibraryView() {
    state.activeTab = 'tracker';
    state.activeGame = null;
    updateNavTabsUi();
    $('loginView').classList.add('hidden');
    $('localGamesView').classList.add('hidden');
    $('statsView').classList.add('hidden');
    $('detailView').classList.add('hidden');
    $('libraryView').classList.remove('hidden');
    $('profilePill').classList.remove('hidden');
    $('syncBtn').classList.remove('hidden');
    $('settingsBtn').classList.remove('hidden');
  }

  function showLocalGamesView() {
    state.activeTab = 'local';
    state.activeGame = null;
    updateNavTabsUi();
    $('loginView').classList.add('hidden');
    $('libraryView').classList.add('hidden');
    $('statsView').classList.add('hidden');
    $('detailView').classList.add('hidden');
    $('localGamesView').classList.remove('hidden');
    const signed = state.isConnected || state.games.length > 0;
    $('profilePill').classList.toggle('hidden', !signed);
    $('syncBtn').classList.toggle('hidden', !signed);
    $('settingsBtn').classList.remove('hidden');
    $('localSignInPromptBtn').classList.toggle('hidden', signed);
    renderLocalLibraryAll();
  }

  async function showStatsView() {
    state.activeTab = 'stats';
    state.activeGame = null;
    updateNavTabsUi();
    $('loginView').classList.add('hidden');
    $('libraryView').classList.add('hidden');
    $('localGamesView').classList.add('hidden');
    $('detailView').classList.add('hidden');
    $('statsView').classList.remove('hidden');
    const signed = state.isConnected || state.games.length > 0;
    $('profilePill').classList.toggle('hidden', !signed);
    $('syncBtn').classList.toggle('hidden', !signed);
    $('settingsBtn').classList.remove('hidden');
    await loadAndRenderStats();
  }

  function showDetailView() {
    $('loginView').classList.add('hidden');
    $('libraryView').classList.add('hidden');
    $('localGamesView').classList.add('hidden');
    $('statsView').classList.add('hidden');
    $('detailView').classList.remove('hidden');
    window.scrollTo({ top: 0, behavior: 'instant' });
  }

  async function syncLibrary({ quiet = false } = {}) {
    if (state.isSyncing) return;
    state.isSyncing = true;
    const btn = $('syncBtn');
    btn.disabled = true;
    $('syncBtnIcon').textContent = '⏳';
    $('syncBtnLabel').textContent = t('topbar.syncing');
    $('syncStatusText').textContent = t('sync.inProgress');

    try {
      const data = await invokeHost('syncLibrary', { hydrateRecent: true });
      applyBootstrapData(data);
      if (!quiet) {
        showToast(t('toast.syncDone', { count: state.games.length }), 'success');
      }
    } catch (err) {
      showToast(t('toast.syncFail', { err: err.message }), 'error', 5000);
    } finally {
      state.isSyncing = false;
      btn.disabled = false;
      $('syncBtnIcon').textContent = '⚡';
      $('syncBtnLabel').textContent = t('topbar.sync');
      updateSyncTimestampLabel();
    }
  }

  // --- Header & Stats ---
  function renderProfileAndHeader() {
    const p = state.profile;
    if (p) {
      $('profilePersonaName').textContent = p.personaName || p.steamId64 || 'Steam Player';
      if (p.avatarUrl) $('profileAvatar').src = p.avatarUrl;
      $('settingsAccountInfo').textContent = t('settings.accountCurrent', {
        name: p.personaName || '--',
        id: p.steamId64 || '--'
      });
    } else {
      $('settingsAccountInfo').textContent = t('settings.accountCurrent', { name: '--', id: '--' });
    }

    const modeBadge = $('profileAuthBadge');
    const cloudStatus = $('settingsCloudStatus');
    const cloudBtn = $('settingsSteamLoginBtn');
    if (state.hasCloudAuth) {
      modeBadge.textContent = state.authMode === 'api_key' ? t('auth.badgeApiKey') : t('auth.badgeCloud');
      cloudStatus.textContent = t('settings.cloudEnabled');
      cloudBtn.textContent = t('settings.cloudReloginBtn');
    } else {
      modeBadge.textContent = t('auth.badgeLocal');
      cloudStatus.textContent = t('settings.cloudLocal');
      cloudBtn.textContent = t('settings.cloudLoginBtn');
    }

    $('settingsCachePath').textContent = state.cachePath || '--';
    updateHeaderStats();
    updateSyncTimestampLabel();
  }

  function updateHeaderStats() {
    const active = state.games.filter((g) => !g.isIgnored);
    const withAch = active.filter((g) => g.hasAchievements && g.totalAchievements > 0);
    const completed = withAch.filter((g) => g.isCompleted100).length;
    const inProgress = withAch.filter((g) => g.currentAchievements > 0 && !g.isCompleted100).length;
    const unlockedTotal = withAch.reduce((acc, g) => acc + (g.currentAchievements || 0), 0);
    const started = withAch.filter((g) => g.currentAchievements > 0);
    const avgPct = started.length > 0
      ? Math.round(started.reduce((acc, g) => acc + Math.min(100, g.progressPercentage || 0), 0) / started.length)
      : 0;

    $('profilePerfectCount').textContent = String(completed);
    $('statUnlockedTotal').textContent = t('header.unlockedCount', { count: unlockedTotal.toLocaleString() });
    $('statIncomplete').textContent = t('header.inProgressCount', { count: inProgress });
    $('statCompletionRate').textContent = t('header.avgCompletion', { pct: avgPct });

    const totalMins = active.reduce((acc, g) => acc + (g.minutesPlayed > 0 ? g.minutesPlayed : 0), 0);
    const hoursWrap = $('statTotalHoursWrap');
    if (totalMins > 0) {
      const hrs = Math.round(totalMins / 60);
      $('statTotalHours').textContent = t('header.totalHours', { hours: hrs.toLocaleString() });
      hoursWrap.classList.remove('hidden');
    } else {
      hoursWrap.classList.add('hidden');
    }
  }

  function updateSyncTimestampLabel() {
    if (state.isSyncing) return;
    $('syncStatusText').textContent = state.lastSyncUtc
      ? t('sync.lastSync', { time: formatRelativeTime(state.lastSyncUtc) })
      : t('sync.never');
  }

  // --- Library Rendering ---
  function renderLibraryAll() {
    renderLostCompletionBanner();
    renderCloudUpgradeBanner();
    renderRecentSpotlight();
    updateFilterCounts();
    renderLibraryList();
  }

  function renderCloudUpgradeBanner() {
    const bar = $('cloudUpgradeBar');
    const shouldShow = state.isConnected && !state.hasCloudAuth && !state.cloudBannerDismissed;
    bar.classList.toggle('hidden', !shouldShow);
  }

  function renderLostCompletionBanner() {
    const lost = state.games.filter((g) => g.lostCompletionAlert);
    const banner = $('lostCompletionBanner');
    if (lost.length === 0) {
      banner.classList.add('hidden');
      return;
    }
    banner.classList.remove('hidden');
    const names = lost.slice(0, 3).map(getPrimaryGameTitle).join(isChineseUi() ? '、' : ', ');
    $('lostBannerTitle').textContent = t('banner.lostTitle', { count: lost.length });
    $('lostBannerSub').textContent = t('banner.lostSub', {
      names,
      more: lost.length > 3 ? t('banner.lostMore') : ''
    });
  }

  function renderRecentSpotlight() {
    const recentGrid = $('recentGrid');
    const recentGames = [...state.games]
      .filter((g) => !g.isIgnored && g.hasAchievements && g.totalAchievements > 0)
      .sort((a, b) => (b.lastTimePlayedUtc || '').localeCompare(a.lastTimePlayedUtc || ''))
      .slice(0, 8);

    if (recentGames.length === 0) {
      $('recentSection').classList.add('hidden');
      return;
    }
    $('recentSection').classList.remove('hidden');
    recentGrid.classList.toggle('hidden', state.recentCollapsed);
    $('toggleRecentBtn').textContent = state.recentCollapsed ? t('recent.expand') : t('recent.collapse');

    recentGrid.innerHTML = recentGames.map((g) => {
      const st = getGameStatusInfo(g);
      const pct = Math.min(100, Math.round(g.progressPercentage || 0));
      const cardCls = g.lostCompletionAlert ? 'is-alert' : (g.isCompleted100 ? 'is-complete' : '');
      const achText = t('card.achCountShort', { cur: g.currentAchievements, tot: g.totalAchievements });
      const ptText = formatPlaytime(g.minutesPlayed, true);
      const cover = g.headerImage || getSteamHeaderFallback(g.appId);
      return `
        <div class="recent-card ${cardCls}" data-open-game="${g.appId}" data-ctx-appid="${g.appId}">
          <img class="recent-cover" src="${esc(cover)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
          <div class="recent-info">
            <div class="recent-title" title="${esc(getPrimaryGameTitle(g))}">${esc(getPrimaryGameTitle(g))}</div>
            <div class="recent-sub">
              ${esc(formatRelativeTime(g.lastTimePlayedUtc))} · ${esc(achText)}${ptText ? ` · ⏱️ ${esc(ptText)}` : ''}
            </div>
            <div style="display:flex;align-items:center;justify-content:space-between;gap:6px;margin-bottom:5px;">
              <span class="status-badge ${st.cls}">${esc(st.text)}</span>
              <span style="font-size:11.5px;font-weight:700;color:var(--text-secondary)">${pct}%</span>
            </div>
            <div class="progress-track">
              <div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div>
            </div>
          </div>
        </div>
      `;
    }).join('');
  }

  function getBaseLibraryPool() {
    return state.games.filter((g) =>
      !g.isIgnored &&
      (!state.hideNoAch || (g.hasAchievements && g.totalAchievements > 0)) &&
      (!state.hideProfileLimited || !g.isProfileLimited)
    );
  }

  function updateFilterCounts() {
    const pool = getBaseLibraryPool();
    const counts = {
      all: pool.length,
      incomplete: pool.filter((g) => g.totalAchievements > 0 && g.currentAchievements > 0 && !g.isCompleted100).length,
      completed: pool.filter((g) => g.isCompleted100).length,
      newdlc: pool.filter((g) => g.lostCompletionAlert).length,
      almost: pool.filter((g) => g.totalAchievements > 0 && g.currentAchievements > 0 && !g.isCompleted100 && (g.progressPercentage || 0) >= 75).length,
      watchlist: pool.filter((g) => g.watchlistPinned).length,
      installed: pool.filter((g) => !!findInstalledMatchForGame(g)).length,
      ignored: state.games.filter((g) => g.isIgnored).length
    };

    document.querySelectorAll('[data-count]').forEach((el) => {
      const key = el.getAttribute('data-count');
      if (key && key in counts) el.textContent = String(counts[key]);
    });
  }

  function getFilteredGames() {
    let list = state.libraryFilter === 'ignored'
      ? state.games.filter((g) => g.isIgnored)
      : getBaseLibraryPool();

    switch (state.libraryFilter) {
      case 'incomplete':
        list = list.filter((g) => g.totalAchievements > 0 && g.currentAchievements > 0 && !g.isCompleted100);
        break;
      case 'completed':
        list = list.filter((g) => g.isCompleted100);
        break;
      case 'newdlc':
        list = list.filter((g) => g.lostCompletionAlert);
        break;
      case 'almost':
        list = list.filter((g) => g.totalAchievements > 0 && g.currentAchievements > 0 && !g.isCompleted100 && (g.progressPercentage || 0) >= 75);
        break;
      case 'watchlist':
        list = list.filter((g) => g.watchlistPinned);
        break;
      case 'installed':
        list = list.filter((g) => !!findInstalledMatchForGame(g));
        break;
      case 'ignored':
        break;
    }

    const q = state.searchQuery.trim().toLowerCase();
    if (q) {
      list = list.filter((g) =>
        (g.nameEn || '').toLowerCase().includes(q) ||
        (g.nameZh || '').toLowerCase().includes(q) ||
        String(g.appId).includes(q)
      );
    }

    const sorted = [...list];
    switch (state.sortBy) {
      case 'recent':
        sorted.sort((a, b) => (b.lastTimePlayedUtc || '').localeCompare(a.lastTimePlayedUtc || ''));
        break;
      case 'playtimeDesc':
        sorted.sort((a, b) => (b.minutesPlayed ?? -1) - (a.minutesPlayed ?? -1));
        break;
      case 'playtimeAsc':
        sorted.sort((a, b) => {
          const ma = a.minutesPlayed != null ? a.minutesPlayed : Number.MAX_SAFE_INTEGER;
          const mb = b.minutesPlayed != null ? b.minutesPlayed : Number.MAX_SAFE_INTEGER;
          return ma - mb;
        });
        break;
      case 'progressDesc':
        sorted.sort((a, b) => (b.progressPercentage || 0) - (a.progressPercentage || 0));
        break;
      case 'progressAsc':
        sorted.sort((a, b) => (a.progressPercentage || 0) - (b.progressPercentage || 0));
        break;
      case 'remainingAsc':
        sorted.sort((a, b) => {
          const ra = a.totalAchievements > 0 && !a.isCompleted100 ? Math.max(0, a.totalAchievements - a.currentAchievements) : 999999;
          const rb = b.totalAchievements > 0 && !b.isCompleted100 ? Math.max(0, b.totalAchievements - b.currentAchievements) : 999999;
          return ra - rb;
        });
        break;
      case 'nameAsc':
        sorted.sort((a, b) => getPrimaryGameTitle(a).localeCompare(getPrimaryGameTitle(b), window.I18n?.code || 'zh-CN'));
        break;
    }

    return sorted;
  }

  const LIBRARY_CHUNK_SIZE = 60;
  let libraryObserver = null;

  function renderGameCardHtml(g) {
    const st = getGameStatusInfo(g);
    const pct = Math.min(100, Math.round(g.progressPercentage || 0));
    const subTitle = getSecondaryGameTitle(g);
    const cardCls = `${g.lostCompletionAlert ? 'is-alert' : (g.isCompleted100 ? 'is-complete' : '')} ${g.isIgnored ? 'is-ignored' : ''}`;
    const achStr = g.totalAchievements > 0
      ? t('card.achCount', { cur: g.currentAchievements, tot: g.totalAchievements })
      : t('badge.noAch');
    const localMatch = findInstalledMatchForGame(g);
    const playBtnHtml = localMatch
      ? `<button class="quick-play-btn" data-launch-appid="${g.appId}" data-launch-name="${esc(getPrimaryGameTitle(g))}" title="${esc(t('card.quickPlayTitle'))}">${esc(t('card.quickPlay'))}</button>`
      : '';
    const restoreBtnHtml = g.isIgnored
      ? `<button class="quick-play-btn" data-unignore-appid="${g.appId}">${esc(t('detail.unignoreBtn'))}</button>`
      : '';
    const limitedBadge = g.isProfileLimited
      ? `<span class="status-badge badge-limited" style="backdrop-filter:blur(8px);" title="${esc(t('badge.profileLimitedTitle'))}">${esc(t('badge.profileLimited'))}</span>`
      : '';
    const ptShort = formatPlaytime(g.minutesPlayed, true);
    const cover = g.headerImage || getSteamHeaderFallback(g.appId);

    return `
      <article class="game-card ${cardCls}" data-open-game="${g.appId}" data-ctx-appid="${g.appId}">
        <div class="game-banner-wrap">
          <img class="game-banner" src="${esc(cover)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
          <div class="game-banner-overlay">
            <div style="display:flex;gap:5px;flex-wrap:wrap;">
              <span class="status-badge ${st.cls}" style="backdrop-filter:blur(8px);">${esc(st.text)}</span>
              ${localMatch ? `<span class="status-badge badge-installed" style="backdrop-filter:blur(8px);">${esc(t('badge.installed'))}</span>` : ''}
              ${limitedBadge}
            </div>
            <button class="watch-star ${g.watchlistPinned ? 'pinned' : ''}" data-watch="${g.appId}" title="${esc(g.watchlistPinned ? t('card.watchRemove') : t('card.watchAdd'))}">${g.watchlistPinned ? '⭐' : '☆'}</button>
          </div>
        </div>
        <div class="game-card-body">
          <div>
            <div class="game-title" title="${esc(getPrimaryGameTitle(g))}">${esc(getPrimaryGameTitle(g))}</div>
            ${subTitle ? `<div class="game-en-sub" title="${esc(subTitle)}">${esc(subTitle)}</div>` : ''}
          </div>
          <div style="display:flex;flex-direction:column;gap:5px;">
            <div class="game-progress-row">
              <span>${esc(achStr)}</span>
              <span><strong>${pct}%</strong></span>
            </div>
            <div class="progress-track">
              <div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div>
            </div>
          </div>
          <div class="game-footer-row">
            <span>${ptShort ? `⏱️ ${esc(ptShort)} · ` : ''}${esc(formatRelativeTime(g.lastTimePlayedUtc))}</span>
            <span style="display:inline-flex;align-items:center;gap:6px;">${restoreBtnHtml}${playBtnHtml}<span>${esc(g.hasCachedDetails ? t('card.cached') : t('card.viewDetails'))}</span></span>
          </div>
        </div>
      </article>
    `;
  }

  function renderGameRowHtml(g) {
    const st = getGameStatusInfo(g);
    const pct = Math.min(100, Math.round(g.progressPercentage || 0));
    const subTitle = getSecondaryGameTitle(g);
    const achStr = g.totalAchievements > 0 ? t('card.achCount', { cur: g.currentAchievements, tot: g.totalAchievements }) : t('badge.noAch');
    const ptShort = formatPlaytime(g.minutesPlayed, true);
    const cover = g.headerImage || getSteamHeaderFallback(g.appId);
    const limitedTag = g.isProfileLimited
      ? ` <span class="platform-tag" title="${esc(t('badge.profileLimitedTitle'))}">${esc(t('badge.profileLimited'))}</span>`
      : '';
    return `
      <article class="game-row ${g.lostCompletionAlert ? 'is-alert' : ''}" data-open-game="${g.appId}" data-ctx-appid="${g.appId}">
        <img class="game-row-cover" src="${esc(cover)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
        <div class="game-row-title">
          <strong>${esc(getPrimaryGameTitle(g))}${limitedTag}</strong>
          <span>${esc(subTitle || `AppID: ${g.appId}`)}</span>
        </div>
        <div><span class="status-badge ${st.cls}">${esc(st.text)}</span></div>
        <div style="font-size:12.5px;color:var(--text-secondary)">${esc(achStr)}${ptShort ? `<div style="font-size:11px;color:var(--text-muted)">⏱️ ${esc(ptShort)}</div>` : ''}</div>
        <div>
          <div style="font-size:12px;margin-bottom:4px;"><strong>${pct}%</strong></div>
          <div class="progress-track"><div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div></div>
        </div>
        <div style="font-size:12px;color:var(--text-muted);text-align:right">${esc(formatRelativeTime(g.lastTimePlayedUtc))}</div>
        <button class="watch-star-inline ${g.watchlistPinned ? 'pinned' : ''}" data-watch="${g.appId}">${g.watchlistPinned ? '⭐' : '☆'}</button>
      </article>
    `;
  }

  function appendNextLibraryChunk() {
    const container = $('gamesContainer');
    const sentinel = $('libraryScrollSentinel');
    const total = state.filteredLibraryCache.length;
    if (state.renderedLibraryCount >= total) {
      if (sentinel) sentinel.classList.add('hidden');
      return;
    }

    const slice = state.filteredLibraryCache.slice(
      state.renderedLibraryCount,
      state.renderedLibraryCount + LIBRARY_CHUNK_SIZE
    );
    const html = state.viewMode === 'grid'
      ? slice.map(renderGameCardHtml).join('')
      : slice.map(renderGameRowHtml).join('');

    container.insertAdjacentHTML('beforeend', html);
    state.renderedLibraryCount += slice.length;

    if (sentinel) {
      if (state.renderedLibraryCount < total) {
        sentinel.textContent = t('library.loadMore', { shown: state.renderedLibraryCount, total });
        sentinel.classList.remove('hidden');
      } else {
        sentinel.classList.add('hidden');
      }
    }
  }

  function ensureLibraryObserver() {
    if (libraryObserver) return;
    const sentinel = $('libraryScrollSentinel');
    if (!sentinel || typeof IntersectionObserver === 'undefined') return;
    libraryObserver = new IntersectionObserver((entries) => {
      if (entries.some((e) => e.isIntersecting)) {
        appendNextLibraryChunk();
      }
    }, { rootMargin: '360px 0px' });
    libraryObserver.observe(sentinel);
  }

  function renderLibraryList() {
    const games = getFilteredGames();
    const container = $('gamesContainer');
    const empty = $('gamesEmptyState');
    const sentinel = $('libraryScrollSentinel');

    $('libraryResultInfo').textContent = t('library.resultInfo', { shown: games.length, total: state.games.length });

    state.filteredLibraryCache = games;
    state.renderedLibraryCount = 0;
    container.innerHTML = '';

    if (games.length === 0) {
      empty.classList.remove('hidden');
      if (sentinel) sentinel.classList.add('hidden');
      return;
    }

    empty.classList.add('hidden');
    container.className = state.viewMode === 'grid' ? 'games-grid' : 'games-list';
    ensureLibraryObserver();
    appendNextLibraryChunk();
  }

  // --- Local Installed Games Library Rendering ---
  function getEnrichedLocalGames() {
    return state.installedGames.map((loc) => {
      const game = findGameMatchForInstalled(loc);
      const isComplete = !!(game && game.isCompleted100);
      const isIncomplete = !!(game && game.totalAchievements > 0 && game.currentAchievements > 0 && !game.isCompleted100);
      const isUnstarted = !game || game.currentAchievements === 0;
      return { loc, game, isComplete, isIncomplete, isUnstarted };
    });
  }

  function renderLocalLibraryAll() {
    const items = getEnrichedLocalGames();
    $('navLocalCount').textContent = String(items.length);

    const completedCount = items.filter((i) => i.isComplete).length;
    const incompleteCount = items.filter((i) => i.isIncomplete).length;
    const unstartedCount = items.filter((i) => i.isUnstarted).length;
    const totalBytes = items.reduce((acc, i) => acc + (i.loc.sizeOnDiskBytes || 0), 0);
    const completedBytes = items.filter((i) => i.isComplete).reduce((acc, i) => acc + (i.loc.sizeOnDiskBytes || 0), 0);

    if (items.length === 0) {
      $('localSummarySub').textContent = t('local.subtitleEmpty');
    } else if (state.isConnected || state.games.length > 0) {
      const freeableStr = completedBytes > 0 ? t('local.freeableSuffix', { size: formatBytes(completedBytes) }) : '';
      $('localSummarySub').textContent = t('local.subtitleConnected', {
        total: items.length,
        size: formatBytes(totalBytes),
        completed: completedCount,
        freeable: freeableStr,
        inProgress: incompleteCount,
        unstarted: unstartedCount
      });
    } else {
      $('localSummarySub').textContent = t('local.subtitleGuest', {
        total: items.length,
        size: formatBytes(totalBytes)
      });
    }

    const counts = {
      all: items.length,
      incomplete: incompleteCount,
      completed: completedCount,
      unstarted: unstartedCount
    };
    document.querySelectorAll('[data-local-count]').forEach((el) => {
      const k = el.getAttribute('data-local-count');
      if (k && k in counts) el.textContent = String(counts[k]);
    });

    let filtered = items;
    if (state.localFilter === 'incomplete') filtered = items.filter((i) => i.isIncomplete);
    else if (state.localFilter === 'completed') filtered = items.filter((i) => i.isComplete);
    else if (state.localFilter === 'unstarted') filtered = items.filter((i) => i.isUnstarted);

    const q = state.localSearch.trim().toLowerCase();
    if (q) {
      filtered = filtered.filter(({ loc, game }) =>
        (loc.displayName || '').toLowerCase().includes(q) ||
        (loc.driveLetter || '').toLowerCase().includes(q) ||
        (loc.installPath || '').toLowerCase().includes(q) ||
        String(loc.appId).includes(q) ||
        (game?.nameZh || '').toLowerCase().includes(q) ||
        (game?.nameEn || '').toLowerCase().includes(q)
      );
    }

    const sorted = [...filtered];
    switch (state.localSort) {
      case 'recent':
        sorted.sort((a, b) => (b.game?.lastTimePlayedUtc || b.loc.lastPlayedUtc || '').localeCompare(a.game?.lastTimePlayedUtc || a.loc.lastPlayedUtc || ''));
        break;
      case 'playtimeDesc':
        sorted.sort((a, b) => (b.game?.minutesPlayed ?? -1) - (a.game?.minutesPlayed ?? -1));
        break;
      case 'sizeDesc':
        sorted.sort((a, b) => (b.loc.sizeOnDiskBytes || 0) - (a.loc.sizeOnDiskBytes || 0));
        break;
      case 'incompleteFirst':
        sorted.sort((a, b) => {
          const rank = (x) => (x.game?.lostCompletionAlert ? 0 : x.isIncomplete ? 1 : x.isUnstarted ? 2 : 3);
          const diff = rank(a) - rank(b);
          if (diff !== 0) return diff;
          return (b.game?.progressPercentage || 0) - (a.game?.progressPercentage || 0);
        });
        break;
      case 'progressDesc':
        sorted.sort((a, b) => (b.game?.progressPercentage || -1) - (a.game?.progressPercentage || -1));
        break;
      case 'nameAsc':
        sorted.sort((a, b) => (a.loc.displayName || '').localeCompare(b.loc.displayName || '', window.I18n?.code || 'zh-CN'));
        break;
    }

    const grid = $('localGamesGrid');
    const empty = $('localEmptyState');

    if (sorted.length === 0) {
      grid.innerHTML = '';
      empty.classList.remove('hidden');
      return;
    }

    empty.classList.add('hidden');
    grid.innerHTML = sorted.map(({ loc, game, isComplete }) => {
      const titlePrimary = game ? getPrimaryGameTitle(game) : loc.displayName;
      const titleSub = game ? getSecondaryGameTitle(game) : `AppID: ${loc.appId}`;
      const cover = (game && game.headerImage) ? game.headerImage : (loc.localCoverUrl || getSteamHeaderFallback(loc.appId));
      const cardCls = game?.lostCompletionAlert ? 'is-alert' : (isComplete ? 'is-complete' : '');

      let badgeHtml = `<span class="status-badge badge-incomplete">${esc(t('badge.unstarted'))}</span>`;
      let progressHtml = `<div class="game-progress-row"><span>${esc(state.isConnected ? t('local.noProgressConnected') : t('local.noProgressGuest'))}</span><span>--</span></div>`;

      if (game && game.totalAchievements > 0) {
        const st = getGameStatusInfo(game);
        const pct = Math.min(100, Math.round(game.progressPercentage || 0));
        badgeHtml = `<span class="status-badge ${st.cls}">${esc(st.text)}</span>`;
        progressHtml = `
          <div class="game-progress-row">
            <span>${esc(t('card.achCount', { cur: game.currentAchievements, tot: game.totalAchievements }))}</span>
            <span><strong>${pct}%</strong></span>
          </div>
          <div class="progress-track">
            <div class="progress-fill ${st.progressCls}" style="width:${pct}%"></div>
          </div>
        `;
      }

      const sizeStr = formatBytes(loc.sizeOnDiskBytes);
      const lastPlayed = game?.lastTimePlayedUtc || loc.lastPlayedUtc;

      return `
        <article class="local-card ${cardCls}" data-ctx-appid="${loc.appId}">
          <div class="local-card-head">
            <img class="local-cover" src="${esc(cover)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="local-card-info">
              <div class="local-card-title" title="${esc(titlePrimary)}">${esc(titlePrimary)}</div>
              ${titleSub ? `<div class="local-card-sub" title="${esc(titleSub)}">${esc(titleSub)}</div>` : ''}
              <div class="local-card-tags">
                ${badgeHtml}
                ${loc.driveLetter ? `<span class="platform-tag">💾 ${esc(loc.driveLetter)}${sizeStr ? ` · ${esc(sizeStr)}` : ''}</span>` : ''}
                ${game && game.minutesPlayed != null ? `<span class="platform-tag">⏱️ ${esc(formatPlaytime(game.minutesPlayed, true))}</span>` : ''}
                ${lastPlayed ? `<span class="platform-tag">${esc(formatRelativeTime(lastPlayed))}</span>` : ''}
              </div>
            </div>
          </div>

          <div style="display:flex;flex-direction:column;gap:6px;">
            ${progressHtml}
          </div>

          <div class="local-card-actions">
            <button class="btn btn-primary btn-sm btn-play-main" data-launch-appid="${loc.appId}" data-launch-name="${esc(titlePrimary)}">${esc(t('local.launchBtn'))}</button>
            ${state.isConnected ? `<button class="btn btn-secondary btn-sm" data-open-local-ach="${loc.appId}">${esc(t('local.viewAchBtn'))}</button>` : ''}
            <button class="btn btn-ghost btn-sm" data-open-folder="${esc(loc.installPath)}" title="${esc(t('local.openFolderTitle', { path: loc.installPath }))}">📁</button>
            <button class="btn btn-danger-soft btn-sm" data-uninstall-appid="${loc.appId}" data-uninstall-name="${esc(titlePrimary)}" title="${esc(t('ctx.uninstall'))}">🗑️</button>
          </div>
        </article>
      `;
    }).join('');
  }

  // --- Game Detail & Bilingual Achievements ---
  async function openGameDetail(appId, forceRefresh = false, fallbackLocal = null) {
    const id = Number(appId);
    if (!id) return;

    let game = state.games.find((g) => g.appId === id);
    if (!game && fallbackLocal) {
      game = {
        appId: fallbackLocal.appId,
        nameEn: fallbackLocal.displayName,
        nameZh: fallbackLocal.displayName,
        headerImage: fallbackLocal.localCoverUrl || getSteamHeaderFallback(fallbackLocal.appId),
        lastTimePlayedUtc: fallbackLocal.lastPlayedUtc || '',
        currentAchievements: 0,
        totalAchievements: 0,
        progressPercentage: 0,
        hasAchievements: true,
        isCompleted100: false,
        everCompleted100: false,
        lostCompletionAlert: false,
        watchlistPinned: false
      };
    }
    if (!game) return;

    if (!forceRefresh) {
      state.returnTab = state.activeTab;
    }
    state.activeGame = game;
    state.activeAchievements = [];

    // ALWAYS default to English when opening a game
    if (!forceRefresh) {
      state.achLang = 'en';
      state.achFilter = 'all';
      state.achSearch = '';
      state.revealedSecrets.clear();
      $('achSearchInput').value = '';
      $('clearAchSearchBtn').classList.add('hidden');
      updateLangButtonsUi();
      updateAchFilterPillsUi();
    }

    showDetailView();
    renderDetailHero();
    setAchLoading(true);

    try {
      const res = await invokeHost('getGameAchievements', { appId: id, forceRefresh });
      if (!state.activeGame || state.activeGame.appId !== id) return;

      if (res.game) {
        if (!res.game.nameEn && state.activeGame.nameEn) res.game.nameEn = state.activeGame.nameEn;
        if (!res.game.nameZh && state.activeGame.nameZh) res.game.nameZh = state.activeGame.nameZh;
        if (!res.game.headerImage && state.activeGame.headerImage) res.game.headerImage = state.activeGame.headerImage;
        state.activeGame = res.game;
        const idx = state.games.findIndex((g) => g.appId === id);
        if (idx >= 0) state.games[idx] = res.game;
      }
      state.activeAchievements = Array.isArray(res.achievements) ? res.achievements : [];
      renderDetailHero();
      updateTranslateButtonVisibility();
      updateAchCounts();
      renderAchievementsList();

      if (forceRefresh) {
        showToast(t('toast.detailRefreshed'), 'success');
      }
    } catch (err) {
      showToast(t('toast.detailFail', { err: err.message }), 'error', 5000);
      $('achEmptyTitle').textContent = t('ach.emptyNoDataTitle');
      $('achEmptyDesc').textContent = err.message;
      $('achEmptyState').classList.remove('hidden');
    } finally {
      setAchLoading(false);
    }
  }

  function setAchLoading(loading) {
    state.isLoadingAch = loading;
    $('achLoadingBox').classList.toggle('hidden', !loading);
    if (loading) {
      $('achList').innerHTML = '';
      $('achEmptyState').classList.add('hidden');
    }
  }

  function renderDetailHero() {
    const g = state.activeGame;
    if (!g) return;
    const st = getGameStatusInfo(g);
    const pct = Math.min(100, Math.round(g.progressPercentage || 0));

    $('detailCover').src = g.headerImage || getSteamHeaderFallback(g.appId);
    $('detailTitlePrimary').textContent = state.achLang === 'en'
      ? (g.nameEn || getPrimaryGameTitle(g))
      : getPrimaryGameTitle(g);

    const altTitle = state.achLang === 'en'
      ? (g.nameZh && g.nameZh !== g.nameEn ? g.nameZh : '')
      : getSecondaryGameTitle(g);
    $('detailTitleSecondary').textContent = altTitle;

    const badge = $('detailStatusBadge');
    badge.className = `status-badge ${st.cls}`;
    badge.textContent = st.text;

    const installedMatch = findInstalledMatchForGame(g);
    const playtimeStr = formatPlaytime(g.minutesPlayed, false);
    const playtimeTag = playtimeStr
      ? `<span class="platform-tag" style="color:var(--steam-cyan);font-weight:600;">${esc(t('detail.playtime', { time: playtimeStr }))}</span>`
      : `<span class="platform-tag">${esc(t('detail.playtimeNone'))}</span>`;
    const recent2wTag = g.minutesPlayed2Weeks > 0
      ? `<span class="platform-tag">${esc(t('detail.recent2w', { time: formatPlaytime(g.minutesPlayed2Weeks, true) }))}</span>`
      : '';
    const diskTag = installedMatch && installedMatch.sizeOnDiskBytes > 0
      ? `<span class="platform-tag">💾 ${esc(installedMatch.driveLetter)} · ${esc(formatBytes(installedMatch.sizeOnDiskBytes))}</span>`
      : '';

    const tags = [
      playtimeTag,
      recent2wTag,
      diskTag,
      `<span class="platform-tag">${esc(t('detail.lastPlayed', { time: formatDateTime(g.lastTimePlayedUtc) || t('time.unknown') }))}</span>`,
      `<span class="platform-tag">AppID: ${g.appId}</span>`
    ].filter(Boolean);
    $('detailMetaTags').innerHTML = tags.join('');

    const totalAch = g.totalAchievements || state.activeAchievements.length;
    const unlockedAch = state.activeAchievements.length > 0
      ? state.activeAchievements.filter((a) => a.isUnlocked).length
      : g.currentAchievements;

    $('detailAchCount').textContent = totalAch > 0 ? `${unlockedAch} / ${totalAch}` : `${unlockedAch}`;

    const remAch = totalAch > 0 ? Math.max(0, totalAch - unlockedAch) : 0;
    $('detailRemainingText').textContent = g.isCompleted100
      ? t('detail.congrats100')
      : (remAch > 0 ? t('detail.remainingAch', { count: remAch }) : '');

    $('detailPctText').textContent = `${pct}%`;
    const fill = $('detailProgressFill');
    fill.style.width = `${pct}%`;
    fill.className = `progress-fill ${st.progressCls}`;

    const inHistory = state.games.some((x) => x.appId === g.appId);
    $('detailWatchlistBtn').classList.toggle('hidden', !inHistory);
    $('detailWatchlistBtn').textContent = g.watchlistPinned ? t('detail.watchPinned') : t('detail.watchUnpinned');
    const ignoreBtn = $('detailIgnoreBtn');
    if (ignoreBtn) {
      ignoreBtn.classList.toggle('hidden', !inHistory);
      ignoreBtn.textContent = g.isIgnored ? t('detail.unignoreBtn') : t('detail.ignoreBtn');
    }
    $('detailMark100Btn').classList.toggle('hidden', !inHistory || g.isCompleted100 || g.everCompleted100);

    const launchBtn = $('detailLaunchBtn');
    launchBtn.classList.toggle('hidden', !installedMatch);
    const uninstallBtn = $('detailUninstallBtn');
    if (uninstallBtn) uninstallBtn.classList.toggle('hidden', !installedMatch);
  }

  // --- Stats Dashboard & Unlock Timeline ---
  async function loadAndRenderStats() {
    try {
      const data = await invokeHost('getStatsOverview');
      state.statsData = data;
      renderStatsView(data);
    } catch (err) {
      showToast(err.message, 'error');
    }
  }

  function renderStatsView(s) {
    if (!s) return;
    const totalHrs = Math.round((s.totalMinutesPlayed || 0) / 60).toLocaleString();
    $('statsKpiGrid').innerHTML = `
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiPerfect'))}</div>
        <div class="kpi-value gold">🏆 ${s.perfectGames || 0}</div>
        <div class="kpi-sub">${esc(t('stats.kpiPerfectSub', { eligible: s.eligiblePerfectGames || 0, limited: s.profileLimitedPerfectGames || 0 }))}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiUnlocked'))}</div>
        <div class="kpi-value accent">${Number(s.totalUnlockedAchievements || 0).toLocaleString()}</div>
        <div class="kpi-sub">${esc(t('stats.kpiUnlockedSub', { games: s.gamesWithAchievements || 0, inProgress: s.inProgressGames || 0 }))}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiAvg'))}</div>
        <div class="kpi-value">${s.avgCompletionRate || 0}%</div>
        <div class="kpi-sub">${esc(t('stats.kpiAvgSub', { ignored: s.ignoredGames || 0 }))}</div>
      </div>
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiPlaytime'))}</div>
        <div class="kpi-value">${esc(t('time.hours', { h: totalHrs }))}</div>
        <div class="kpi-sub">${esc(t('stats.kpiPlaytimeSub', { cached: s.cachedDetailGamesCount || 0 }))}</div>
      </div>
    `;

    // 12-Month Activity Bar Chart
    const months = Array.isArray(s.monthlyActivity) ? s.monthlyActivity : [];
    const maxCount = Math.max(1, ...months.map((m) => m.count || 0));
    $('statsMonthlyChart').innerHTML = months.map((m) => {
      const pct = m.count > 0 ? Math.max(6, Math.round((m.count / maxCount) * 100)) : 0;
      const shortLabel = (m.monthKey || '').slice(5);
      return `
        <div class="month-col" title="${esc(m.monthKey)}: ${m.count}">
          <span class="month-count">${m.count > 0 ? m.count : ''}</span>
          <div class="month-bar-wrap">
            <div class="month-bar-fill" style="height:${pct}%"></div>
          </div>
          <span class="month-label">${esc(shortLabel)}</span>
        </div>
      `;
    }).join('');

    const renderAchList = (items, emptyKey, emphasizeRarity = false) => {
      if (!items || items.length === 0) {
        return `<div class="empty-state" style="padding:26px 12px;"><p>${esc(t(emptyKey))}</p></div>`;
      }
      return items.map((item) => {
        const gameName = isChineseUi()
          ? (item.gameNameZh || item.gameNameEn || `App ${item.appId}`)
          : (item.gameNameEn || item.gameNameZh || `App ${item.appId}`);
        const achName = isChineseUi()
          ? (item.achNameZh || item.achNameEn || item.apiName)
          : (item.achNameEn || item.achNameZh || item.apiName);
        const rarityHtml = item.rarityPercentage > 0
          ? `<span class="status-badge ${item.rarityPercentage < 10 ? 'badge-rare' : 'badge-incomplete'}">${item.rarityPercentage < 10 ? '💎' : '📊'} ${item.rarityPercentage.toFixed(1)}%</span>`
          : '';
        return `
          <div class="timeline-row" data-stats-open="${item.appId}">
            <img class="timeline-icon" src="${esc(item.iconUrl || item.gameHeaderImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="timeline-info">
              <div class="timeline-ach" title="${esc(achName)}">${esc(achName)}</div>
              <div class="timeline-game" title="${esc(gameName)}">${esc(gameName)}</div>
            </div>
            <div class="timeline-right">
              ${emphasizeRarity ? rarityHtml : ''}
              ${item.timeUnlockedUtc ? `<span class="timeline-time">${esc(formatDateTime(item.timeUnlockedUtc))}</span>` : ''}
              ${!emphasizeRarity && rarityHtml ? rarityHtml : ''}
            </div>
          </div>
        `;
      }).join('');
    };

    $('statsTimelineList').innerHTML = renderAchList(s.recentUnlocks, 'stats.timelineEmpty', false);
    $('statsRarestList').innerHTML = renderAchList(s.rarestUnlocks, 'stats.rarestEmpty', true);
  }

  // --- Translator Settings UI ---
  async function loadTranslatorSettings() {
    try {
      const cfg = await invokeHost('getTranslatorConfig');
      state.translatorConfig = cfg;
      $('translatorProviderSelect').value = cfg.provider || 'free_auto';
      $('translatorBaseUrlInput').value = cfg.baseUrl || 'https://api.openai.com/v1';
      $('translatorModelInput').value = cfg.model || 'gpt-4o-mini';
      $('translatorApiKeyInput').value = '';
      const hint = $('translatorSavedKeyHint');
      if (cfg.hasApiKey) {
        hint.textContent = t('settings.translatorKeySaved', { preview: cfg.apiKeyPreview || '••••' });
        hint.classList.remove('hidden');
      } else {
        hint.classList.add('hidden');
      }
      updateTranslatorFieldsVisibility();
    } catch {}
  }

  function updateTranslatorFieldsVisibility() {
    const prov = $('translatorProviderSelect').value;
    $('translatorApiFields').classList.toggle('hidden', prov === 'free_auto');
    const openAiBox = $('translatorOpenAiFields');
    if (prov === 'openai_compat') {
      openAiBox.classList.remove('hidden');
      openAiBox.style.display = 'flex';
    } else {
      openAiBox.classList.add('hidden');
    }
  }

  async function toggleIgnoreGame(appId) {
    try {
      const updated = await invokeHost('toggleIgnore', { appId });
      const idx = state.games.findIndex((g) => g.appId === appId);
      if (idx >= 0) state.games[idx] = updated;
      if (state.activeGame && state.activeGame.appId === appId) {
        state.activeGame = updated;
        renderDetailHero();
      }
      updateHeaderStats();
      renderRecentSpotlight();
      updateFilterCounts();
      renderLibraryList();
      showToast(updated.isIgnored ? t('toast.ignored') : t('toast.unignored'), 'success', 2200);
    } catch (err) {
      showToast(err.message, 'error');
    }
  }

  function updateLangButtonsUi() {
    document.querySelectorAll('#langSegment .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-lang') === state.achLang);
    });
    const flipBtn = $('quickFlipLangBtn');
    flipBtn.textContent = state.achLang === 'en' ? t('detail.flipToZh') : t('detail.flipToEn');
    updateTranslateButtonVisibility();
    if (state.activeGame) renderDetailHero();
  }

  function updateTranslateButtonVisibility() {
    const btn = $('translateMissingBtn');
    const missingZh = state.activeAchievements.some((a) => !a.hasOfficialZh && !a.isMachineTranslatedZh);
    const shouldShow = (state.achLang === 'zh' || state.achLang === 'both') && missingZh;
    btn.classList.toggle('hidden', !shouldShow);
  }

  function updateAchFilterPillsUi() {
    document.querySelectorAll('#achFilterPills .pill').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-ach-filter') === state.achFilter);
    });
  }

  function updateAchCounts() {
    const all = state.activeAchievements;
    const counts = {
      all: all.length,
      locked: all.filter((a) => !a.isUnlocked).length,
      unlocked: all.filter((a) => a.isUnlocked).length,
      secret: all.filter((a) => a.isSecret).length,
      rare: all.filter((a) => a.rarityPercentage > 0 && a.rarityPercentage < 10).length
    };
    document.querySelectorAll('[data-ach-count]').forEach((el) => {
      const key = el.getAttribute('data-ach-count');
      if (key && key in counts) el.textContent = String(counts[key]);
    });
  }

  function getDisplayTextForAch(ach, lang) {
    if (lang === 'zh') {
      const name = ach.nameZh || ach.nameEn || 'Unnamed Achievement';
      const desc = ach.descriptionZh || ach.descriptionEn || '';
      return { name, desc };
    }
    const name = ach.nameEn || ach.nameZh || 'Unnamed Achievement';
    const desc = ach.descriptionEn || ach.descriptionZh || '';
    return { name, desc };
  }

  function getFilteredAchievements() {
    let list = [...state.activeAchievements];

    switch (state.achFilter) {
      case 'locked':
        list = list.filter((a) => !a.isUnlocked);
        break;
      case 'unlocked':
        list = list.filter((a) => a.isUnlocked);
        break;
      case 'secret':
        list = list.filter((a) => a.isSecret);
        break;
      case 'rare':
        list = list.filter((a) => a.rarityPercentage > 0 && a.rarityPercentage < 10);
        break;
    }

    const q = state.achSearch.trim().toLowerCase();
    if (q) {
      list = list.filter((a) =>
        (a.nameEn || '').toLowerCase().includes(q) ||
        (a.descriptionEn || '').toLowerCase().includes(q) ||
        (a.nameZh || '').toLowerCase().includes(q) ||
        (a.descriptionZh || '').toLowerCase().includes(q) ||
        (a.apiName || '').toLowerCase().includes(q)
      );
    }

    switch (state.achSort) {
      case 'lockedFirst':
        list.sort((a, b) => {
          if (a.isUnlocked !== b.isUnlocked) return a.isUnlocked ? 1 : -1;
          return (b.rarityPercentage || 0) - (a.rarityPercentage || 0);
        });
        break;
      case 'rarityAsc':
        list.sort((a, b) => (a.rarityPercentage || 999) - (b.rarityPercentage || 999));
        break;
      case 'rarityDesc':
        list.sort((a, b) => (b.rarityPercentage || -1) - (a.rarityPercentage || -1));
        break;
      case 'recentUnlock':
        list.sort((a, b) => {
          if (a.isUnlocked !== b.isUnlocked) return a.isUnlocked ? -1 : 1;
          return (b.timeUnlockedUtc || '').localeCompare(a.timeUnlockedUtc || '');
        });
        break;
      default:
        break;
    }

    return list;
  }

  function renderAchievementsList() {
    const list = getFilteredAchievements();
    const container = $('achList');
    const empty = $('achEmptyState');

    if (list.length === 0) {
      container.innerHTML = '';
      $('achEmptyTitle').textContent = state.activeAchievements.length === 0
        ? t('ach.emptyNoDataTitle')
        : t('ach.emptyFilteredTitle');
      $('achEmptyDesc').textContent = state.activeAchievements.length === 0
        ? t('ach.emptyNoDataDesc')
        : t('ach.emptyFilteredDesc');
      empty.classList.remove('hidden');
      return;
    }

    empty.classList.add('hidden');
    container.innerHTML = list.map((a) => {
      const isHiddenSpoiler = a.isSecret && !a.isUnlocked && !state.showSecrets && !state.revealedSecrets.has(a.apiName);
      const en = getDisplayTextForAch(a, 'en');
      const zh = getDisplayTextForAch(a, 'zh');

      let nameHtml = '';
      let descHtml = '';

      if (isHiddenSpoiler) {
        nameHtml = `<div class="ach-name">🕵️ ${esc(state.achLang === 'en' ? 'Hidden Achievement' : t('ach.hiddenName'))}</div>`;
        descHtml = `<div class="ach-secret-mask" data-reveal-secret="${esc(a.apiName)}">${esc(t('ach.hiddenMask'))}</div>`;
      } else if (state.achLang === 'en') {
        nameHtml = `<div class="ach-name">${esc(en.name)}</div>`;
        descHtml = `<div class="ach-desc">${esc(en.desc || (a.isSecret ? t('ach.hiddenDescEn') : 'No description'))}</div>`;
      } else if (state.achLang === 'zh') {
        nameHtml = `<div class="ach-name">${esc(zh.name)}</div>`;
        descHtml = `<div class="ach-desc">${esc(zh.desc || (a.isSecret ? t('ach.hiddenDescZh') : t('ach.noDesc')))}</div>`;
      } else {
        nameHtml = `
          <div class="ach-name">${esc(en.name)}</div>
          ${zh.name && zh.name !== en.name ? `<div class="ach-name-alt">${esc(zh.name)}</div>` : ''}
        `;
        descHtml = `
          <div class="ach-desc">${esc(en.desc || 'No description')}</div>
          ${zh.desc && zh.desc !== en.desc ? `<div class="ach-desc-alt">${esc(zh.desc)}</div>` : ''}
        `;
      }

      const isRare = a.rarityPercentage > 0 && a.rarityPercentage < 10;
      const secretBadge = a.isSecret ? `<span class="platform-tag">${esc(t('ach.badgeSecret'))}</span>` : '';
      const mtBadge = a.isMachineTranslatedZh && state.achLang !== 'en' ? `<span class="platform-tag">${esc(t('ach.badgeMt'))}</span>` : '';
      const unlockTime = a.isUnlocked && a.timeUnlockedUtc
        ? `<span>${esc(t('ach.unlockedAt', { time: formatDateTime(a.timeUnlockedUtc) }))}</span>`
        : (a.isUnlocked ? `<span>${esc(t('ach.unlocked'))}</span>` : `<span>${esc(t('ach.locked'))}</span>`);

      const imgSrc = a.isUnlocked ? (a.iconUrl || a.iconGrayUrl) : (a.iconGrayUrl || a.iconUrl);
      const needsGrayFilter = !a.isUnlocked && !a.iconGrayUrl;
      const iconHtml = imgSrc
        ? `<img class="ach-icon ${needsGrayFilter ? 'no-gray-src' : ''}" src="${esc(imgSrc)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.style.display='none'" />`
        : `<div class="ach-icon-fallback">${a.isUnlocked ? '🏆' : '🔒'}</div>`;

      const rarityCol = a.rarityPercentage > 0
        ? `<div class="ach-rarity-col"><span class="ach-pct-badge ${isRare ? 'is-rare' : ''}" title="${esc(t('ach.rarityTitle'))}">${isRare ? '💎' : '📊'} ${a.rarityPercentage.toFixed(1)}%</span></div>`
        : '';

      return `
        <article class="ach-card ${a.isUnlocked ? 'unlocked' : 'locked'}">
          <div class="ach-icon-wrap">
            ${iconHtml}
            ${a.isUnlocked ? '<span class="ach-check-dot">✓</span>' : ''}
          </div>
          <div class="ach-main">
            <div class="ach-header-row">
              ${nameHtml}
              ${secretBadge}
              ${mtBadge}
            </div>
            ${descHtml}
            <div class="ach-meta-row">
              <div class="ach-meta-left">
                ${unlockTime}
              </div>
              <div class="ach-actions">
                <button class="mini-btn" data-copy-en="${esc(a.nameEn)}" title="${esc(t('ach.copyEnTitle'))}">${esc(t('ach.copyEn'))}</button>
                <button class="mini-btn" data-guide-sh="${esc(a.nameEn)}" title="${esc(t('ach.guideShTitle'))}">${esc(t('ach.guideSh'))}</button>
                <button class="mini-btn" data-guide-steam="${esc(a.nameEn)}" title="${esc(t('ach.guideSteamTitle'))}">${esc(t('ach.guideSteam'))}</button>
                <button class="mini-btn" data-guide-google="${esc(a.nameEn)}" title="${esc(t('ach.guideGoogleTitle'))}">${esc(t('ach.guideGoogle'))}</button>
                <button class="mini-btn" data-guide-bili="${esc(a.nameZh || a.nameEn)}" title="${esc(t('ach.guideBiliTitle'))}">${esc(t('ach.guideBili'))}</button>
              </div>
            </div>
          </div>
          ${rarityCol}
        </article>
      `;
    }).join('');
  }

  // --- Wire UI Event Listeners ---
  function bindEvents() {
    // Global dismiss for context menu
    document.addEventListener('click', (e) => {
      if (!e.target.closest('#gameContextMenu')) hideContextMenu();
    });
    window.addEventListener('blur', hideContextMenu);
    window.addEventListener('scroll', hideContextMenu, true);

    // Auto-rescan installed games when returning from Steam's uninstall dialog
    window.addEventListener('focus', () => {
      if (state.pendingUninstallRescan) {
        state.pendingUninstallRescan = false;
        setTimeout(rescanLocalGamesQuiet, 600);
      }
    });

    // Context menu right-click triggers on Local Library, Main Library, and Recent Grid
    const handleContextMenu = (e) => {
      const target = e.target.closest('[data-ctx-appid]');
      if (!target) {
        hideContextMenu();
        return;
      }
      showGameContextMenu(e, target.getAttribute('data-ctx-appid'));
    };
    $('localGamesGrid').addEventListener('contextmenu', handleContextMenu);
    $('gamesContainer').addEventListener('contextmenu', handleContextMenu);
    $('recentGrid').addEventListener('contextmenu', handleContextMenu);

    // Context menu action handler
    $('gameContextMenu').addEventListener('click', async (e) => {
      const item = e.target.closest('[data-ctx-action]');
      if (!item) return;
      const action = item.getAttribute('data-ctx-action');
      const appId = Number(item.getAttribute('data-appid'));
      const menu = $('gameContextMenu');
      const gameName = menu.dataset.gameName || '';
      const installPath = menu.dataset.installPath || '';
      hideContextMenu();

      if (action === 'launch') {
        await launchInstalledGame(appId, gameName);
      } else if (action === 'achievements') {
        const loc = state.installedGames.find((x) => x.appId === appId) || null;
        openGameDetail(appId, false, loc);
      } else if (action === 'folder') {
        try {
          await invokeHost('openInstallFolder', { installPath });
        } catch (err) {
          showToast(t('toast.openFolderFail', { err: err.message }), 'error');
        }
      } else if (action === 'store') {
        invokeHost('openUrl', { url: `https://store.steampowered.com/app/${appId}/` });
      } else if (action === 'watch') {
        try {
          const updated = await invokeHost('toggleWatchlist', { appId });
          const idx = state.games.findIndex((g) => g.appId === appId);
          if (idx >= 0) state.games[idx] = updated;
          updateFilterCounts();
          renderLibraryList();
          showToast(updated.watchlistPinned ? t('toast.watchAdded') : t('toast.watchRemoved'), 'success', 1800);
        } catch (err) {
          showToast(err.message, 'error');
        }
      } else if (action === 'ignore') {
        await toggleIgnoreGame(appId);
      } else if (action === 'uninstall') {
        await uninstallInstalledGame(appId, gameName);
      }
    });

    // Language switch in Settings
    $('settingsLanguageSelect').addEventListener('change', async (e) => {
      const code = e.target.value;
      const meta = await window.I18n.setLocale(code, true);
      refreshAllDynamicText();
      showToast(t('toast.localeChanged', { name: meta?.nativeName || code }), 'success', 2400);
    });

    $('openLocalesDirBtn').addEventListener('click', () => {
      invokeHost('openLocalesFolder');
    });

    $('themeToggleBtn').addEventListener('click', () => {
      applyTheme(state.theme === 'dark' ? 'light' : 'dark', true);
    });

    $('themeSegment').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      applyTheme(btn.getAttribute('data-theme-choice') || 'dark', true);
    });

    $('mainNavTabs').addEventListener('click', (e) => {
      const btn = e.target.closest('.nav-tab');
      if (!btn) return;
      const target = btn.getAttribute('data-nav');
      if (target === 'local') {
        showLocalGamesView();
      } else if (target === 'stats') {
        showStatsView();
      } else {
        if (state.isConnected || state.games.length > 0) {
          showLibraryView();
          renderLibraryAll();
        } else {
          showLoginView();
        }
      }
    });

    $('refreshStatsBtn').addEventListener('click', () => loadAndRenderStats());
    $('exportMdBtn').addEventListener('click', async () => {
      try {
        const res = await invokeHost('exportReport', { format: 'md' });
        showToast(t('toast.exported', { file: res.fileName || '' }), 'success', 4000);
      } catch (err) {
        showToast(t('toast.exportFail', { err: err.message }), 'error');
      }
    });
    $('exportCsvBtn').addEventListener('click', async () => {
      try {
        const res = await invokeHost('exportReport', { format: 'csv' });
        showToast(t('toast.exported', { file: res.fileName || '' }), 'success', 4000);
      } catch (err) {
        showToast(t('toast.exportFail', { err: err.message }), 'error');
      }
    });
    const handleStatsRowClick = (e) => {
      const row = e.target.closest('[data-stats-open]');
      if (row) openGameDetail(Number(row.getAttribute('data-stats-open')), false);
    };
    $('statsTimelineList').addEventListener('click', handleStatsRowClick);
    $('statsRarestList').addEventListener('click', handleStatsRowClick);

    $('loginOpenLocalBtn').addEventListener('click', () => showLocalGamesView());
    $('localSignInPromptBtn').addEventListener('click', () => showLoginView());

    // Local Steam Account 1-click connect
    $('localAccountsList').addEventListener('click', async (e) => {
      const btn = e.target.closest('[data-connect-local]');
      if (!btn) return;
      const sid = btn.getAttribute('data-connect-local');
      const errBox = $('loginErrorBox');
      errBox.classList.add('hidden');
      btn.disabled = true;
      try {
        const data = await invokeHost('connectLocalAccount', { steamId64: sid });
        applyBootstrapData(data);
        showToast(t('toast.localConnected', { count: state.games.length }), 'success');
      } catch (err) {
        errBox.textContent = err.message;
        errBox.classList.remove('hidden');
      } finally {
        btn.disabled = false;
      }
    });

    async function startSteamWebLogin(triggerBtn) {
      const errBox = $('loginErrorBox');
      if (errBox) errBox.classList.add('hidden');
      if (triggerBtn) triggerBtn.disabled = true;
      try {
        const data = await invokeHost('loginSteamWeb');
        $('settingsModal').classList.add('hidden');
        applyBootstrapData(data);
        showToast(t('toast.cloudConnected', { count: state.games.length }), 'success');
      } catch (err) {
        if (errBox && !$('loginView').classList.contains('hidden')) {
          errBox.textContent = err.message;
          errBox.classList.remove('hidden');
        } else {
          showToast(err.message, 'error', 4500);
        }
      } finally {
        if (triggerBtn) triggerBtn.disabled = false;
      }
    }

    $('loginSteamWebBtn').addEventListener('click', () => startSteamWebLogin($('loginSteamWebBtn')));
    $('bannerCloudLoginBtn').addEventListener('click', () => startSteamWebLogin($('bannerCloudLoginBtn')));
    $('settingsSteamLoginBtn').addEventListener('click', () => startSteamWebLogin($('settingsSteamLoginBtn')));

    $('dismissCloudBannerBtn').addEventListener('click', () => {
      state.cloudBannerDismissed = true;
      localStorage.setItem('sah_dismiss_cloud_banner', '1');
      $('cloudUpgradeBar').classList.add('hidden');
    });

    $('openApiKeyHelpLink').addEventListener('click', (e) => {
      e.preventDefault();
      invokeHost('openUrl', { url: 'https://steamcommunity.com/dev/apikey' });
    });

    $('manualConnectBtn').addEventListener('click', async () => {
      const steamInput = $('manualSteamIdInput').value.trim();
      const apiKey = $('manualApiKeyInput').value.trim();
      const errBox = $('loginErrorBox');
      errBox.classList.add('hidden');
      if (!steamInput && !apiKey) {
        errBox.textContent = t('login.missingInputErr');
        errBox.classList.remove('hidden');
        return;
      }
      const btn = $('manualConnectBtn');
      btn.disabled = true;
      btn.textContent = t('login.connecting');
      try {
        const data = apiKey
          ? await invokeHost('loginApiKey', { steamInput, apiKey })
          : await invokeHost('loginPublicId', { steamInput });
        applyBootstrapData(data);
        showToast(t('toast.manualConnected', { count: state.games.length }), 'success');
      } catch (err) {
        errBox.textContent = err.message;
        errBox.classList.remove('hidden');
      } finally {
        btn.disabled = false;
        btn.textContent = t('login.manualConnectBtn');
      }
    });

    $('settingsSaveApiKeyBtn').addEventListener('click', async () => {
      const apiKey = $('settingsApiKeyInput').value.trim();
      if (!apiKey) {
        showToast(t('toast.apiKeyEmpty'), 'error');
        return;
      }
      const btn = $('settingsSaveApiKeyBtn');
      btn.disabled = true;
      btn.textContent = t('topbar.syncing');
      try {
        const data = await invokeHost('loginApiKey', {
          steamInput: state.profile?.steamId64 || '',
          apiKey
        });
        $('settingsApiKeyInput').value = '';
        $('settingsModal').classList.add('hidden');
        applyBootstrapData(data);
        showToast(t('toast.apiKeySaved', { count: state.games.length }), 'success');
      } catch (err) {
        showToast(t('toast.saveFail', { err: err.message }), 'error', 5000);
      } finally {
        btn.disabled = false;
        btn.textContent = t('settings.apiKeySaveBtn');
      }
    });

    $('settingsAccountSelect').addEventListener('change', async (e) => {
      const sid = e.target.value;
      if (!sid) return;
      try {
        $('settingsModal').classList.add('hidden');
        const data = await invokeHost('connectLocalAccount', { steamId64: sid });
        applyBootstrapData(data);
        showToast(t('toast.switchedAccount', { name: state.profile?.personaName || sid }), 'success');
      } catch (err) {
        showToast(t('toast.switchFail', { err: err.message }), 'error');
      }
    });

    $('syncBtn').addEventListener('click', () => syncLibrary());

    $('jumpLostFilterBtn').addEventListener('click', () => {
      state.libraryFilter = 'newdlc';
      document.querySelectorAll('#libraryFilterPills .pill').forEach((p) => {
        p.classList.toggle('active', p.getAttribute('data-filter') === 'newdlc');
      });
      renderLibraryList();
    });

    $('toggleRecentBtn').addEventListener('click', () => {
      state.recentCollapsed = !state.recentCollapsed;
      renderRecentSpotlight();
    });

    $('hydrateRecentBtn').addEventListener('click', async () => {
      const btn = $('hydrateRecentBtn');
      btn.disabled = true;
      btn.textContent = t('recent.hydratingBtn');
      try {
        const res = await invokeHost('hydrateRecentGames', { count: 12 });
        if (res.games) state.games = res.games;
        renderLibraryAll();
        showToast(t('toast.hydrated', { count: res.hydratedCount || 0 }), 'success');
      } catch (err) {
        showToast(t('toast.hydrateFail', { err: err.message }), 'error');
      } finally {
        btn.disabled = false;
        btn.textContent = t('recent.hydrateBtn');
      }
    });

    $('libraryFilterPills').addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      state.libraryFilter = btn.getAttribute('data-filter') || 'all';
      document.querySelectorAll('#libraryFilterPills .pill').forEach((p) => p.classList.remove('active'));
      btn.classList.add('active');
      renderLibraryList();
    });

    let searchTimer = null;
    $('gameSearchInput').addEventListener('input', (e) => {
      state.searchQuery = e.target.value;
      $('clearGameSearchBtn').classList.toggle('hidden', !state.searchQuery);
      clearTimeout(searchTimer);
      searchTimer = setTimeout(() => renderLibraryList(), 110);
    });

    $('clearGameSearchBtn').addEventListener('click', () => {
      state.searchQuery = '';
      $('gameSearchInput').value = '';
      $('clearGameSearchBtn').classList.add('hidden');
      renderLibraryList();
    });

    $('gameSortSelect').addEventListener('change', (e) => {
      state.sortBy = e.target.value;
      renderLibraryList();
    });

    $('hideNoAchCheckbox').addEventListener('change', (e) => {
      state.hideNoAch = e.target.checked;
      updateFilterCounts();
      renderLibraryList();
    });

    $('hideProfileLimitedCheckbox').addEventListener('change', (e) => {
      state.hideProfileLimited = e.target.checked;
      updateFilterCounts();
      renderLibraryList();
    });

    $('viewGridBtn').addEventListener('click', () => {
      state.viewMode = 'grid';
      $('viewGridBtn').classList.add('active');
      $('viewListBtn').classList.remove('active');
      renderLibraryList();
    });

    $('viewListBtn').addEventListener('click', () => {
      state.viewMode = 'list';
      $('viewListBtn').classList.add('active');
      $('viewGridBtn').classList.remove('active');
      renderLibraryList();
    });

    // Click delegation for Recent Grid & Games Container
    const handleGameClick = async (e) => {
      const unignoreBtn = e.target.closest('[data-unignore-appid]');
      if (unignoreBtn) {
        e.stopPropagation();
        await toggleIgnoreGame(Number(unignoreBtn.getAttribute('data-unignore-appid')));
        return;
      }

      const launchBtn = e.target.closest('[data-launch-appid]');
      if (launchBtn) {
        e.stopPropagation();
        await launchInstalledGame(
          Number(launchBtn.getAttribute('data-launch-appid')),
          launchBtn.getAttribute('data-launch-name')
        );
        return;
      }

      const watchBtn = e.target.closest('[data-watch]');
      if (watchBtn) {
        e.stopPropagation();
        const appId = Number(watchBtn.getAttribute('data-watch'));
        try {
          const updated = await invokeHost('toggleWatchlist', { appId });
          const idx = state.games.findIndex((g) => g.appId === appId);
          if (idx >= 0) state.games[idx] = updated;
          updateFilterCounts();
          renderLibraryList();
          showToast(updated.watchlistPinned ? t('toast.watchAdded') : t('toast.watchRemoved'), 'success', 1800);
        } catch (err) {
          showToast(err.message, 'error');
        }
        return;
      }

      const card = e.target.closest('[data-open-game]');
      if (card) {
        openGameDetail(Number(card.getAttribute('data-open-game')), false);
      }
    };

    $('recentGrid').addEventListener('click', handleGameClick);
    $('gamesContainer').addEventListener('click', handleGameClick);

    // Local Library controls
    $('rescanLocalBtn').addEventListener('click', async () => {
      const btn = $('rescanLocalBtn');
      btn.disabled = true;
      btn.textContent = t('local.rescanning');
      try {
        const list = await invokeHost('scanLocalGames');
        state.installedGames = Array.isArray(list) ? list : [];
        renderLocalLibraryAll();
        updateFilterCounts();
        showToast(t('toast.rescanDone', { count: state.installedGames.length }), 'success');
      } catch (err) {
        showToast(t('toast.rescanFail', { err: err.message }), 'error');
      } finally {
        btn.disabled = false;
        btn.textContent = t('local.rescanBtn');
      }
    });

    $('localFilterPills').addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      state.localFilter = btn.getAttribute('data-local-filter') || 'all';
      document.querySelectorAll('#localFilterPills .pill').forEach((p) => p.classList.remove('active'));
      btn.classList.add('active');
      renderLocalLibraryAll();
    });

    $('localSearchInput').addEventListener('input', (e) => {
      state.localSearch = e.target.value;
      $('clearLocalSearchBtn').classList.toggle('hidden', !state.localSearch);
      renderLocalLibraryAll();
    });

    $('clearLocalSearchBtn').addEventListener('click', () => {
      state.localSearch = '';
      $('localSearchInput').value = '';
      $('clearLocalSearchBtn').classList.add('hidden');
      renderLocalLibraryAll();
    });

    $('localSortSelect').addEventListener('change', (e) => {
      state.localSort = e.target.value;
      renderLocalLibraryAll();
    });

    $('localGamesGrid').addEventListener('click', async (e) => {
      const launchBtn = e.target.closest('[data-launch-appid]');
      if (launchBtn) {
        await launchInstalledGame(
          Number(launchBtn.getAttribute('data-launch-appid')),
          launchBtn.getAttribute('data-launch-name')
        );
        return;
      }

      const folderBtn = e.target.closest('[data-open-folder]');
      if (folderBtn) {
        const path = folderBtn.getAttribute('data-open-folder') || '';
        try {
          await invokeHost('openInstallFolder', { installPath: path });
        } catch (err) {
          showToast(t('toast.openFolderFail', { err: err.message }), 'error');
        }
        return;
      }

      const uninstallBtn = e.target.closest('[data-uninstall-appid]');
      if (uninstallBtn) {
        await uninstallInstalledGame(
          Number(uninstallBtn.getAttribute('data-uninstall-appid')),
          uninstallBtn.getAttribute('data-uninstall-name')
        );
        return;
      }

      const achBtn = e.target.closest('[data-open-local-ach]');
      if (achBtn) {
        const appId = Number(achBtn.getAttribute('data-open-local-ach'));
        const loc = state.installedGames.find((x) => x.appId === appId);
        openGameDetail(appId, false, loc);
      }
    });

    // Detail View controls
    $('backToLibraryBtn').addEventListener('click', () => {
      if (state.returnTab === 'local') {
        showLocalGamesView();
      } else if (state.returnTab === 'stats') {
        showStatsView();
      } else {
        showLibraryView();
        renderLibraryAll();
      }
    });

    $('detailIgnoreBtn').addEventListener('click', async () => {
      if (state.activeGame) await toggleIgnoreGame(state.activeGame.appId);
    });

    $('detailLaunchBtn').addEventListener('click', async () => {
      if (state.activeGame) {
        await launchInstalledGame(state.activeGame.appId, getPrimaryGameTitle(state.activeGame));
      }
    });

    $('detailUninstallBtn').addEventListener('click', async () => {
      if (state.activeGame) {
        await uninstallInstalledGame(state.activeGame.appId, getPrimaryGameTitle(state.activeGame));
      }
    });

    $('detailStoreBtn').addEventListener('click', () => {
      if (state.activeGame) {
        invokeHost('openUrl', { url: `https://store.steampowered.com/app/${state.activeGame.appId}/` });
      }
    });

    $('detailRefreshBtn').addEventListener('click', () => {
      if (state.activeGame) openGameDetail(state.activeGame.appId, true);
    });

    $('detailWatchlistBtn').addEventListener('click', async () => {
      if (!state.activeGame) return;
      try {
        const updated = await invokeHost('toggleWatchlist', { appId: state.activeGame.appId });
        state.activeGame = updated;
        const idx = state.games.findIndex((g) => g.appId === updated.appId);
        if (idx >= 0) state.games[idx] = updated;
        renderDetailHero();
        showToast(updated.watchlistPinned ? t('toast.watchAdded') : t('toast.watchRemoved'), 'success', 1800);
      } catch (err) {
        showToast(err.message, 'error');
      }
    });

    $('detailMark100Btn').addEventListener('click', async () => {
      if (!state.activeGame) return;
      try {
        const updated = await invokeHost('markPreviouslyCompleted', { appId: state.activeGame.appId });
        state.activeGame = updated;
        const idx = state.games.findIndex((g) => g.appId === updated.appId);
        if (idx >= 0) state.games[idx] = updated;
        renderDetailHero();
        showToast(t('toast.marked100'), 'success');
      } catch (err) {
        showToast(err.message, 'error');
      }
    });

    // Bilingual Language Segment & One-Click Flip
    $('langSegment').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      state.achLang = btn.getAttribute('data-lang') || 'en';
      updateLangButtonsUi();
      renderAchievementsList();
    });

    $('quickFlipLangBtn').addEventListener('click', () => {
      state.achLang = state.achLang === 'en' ? 'zh' : 'en';
      updateLangButtonsUi();
      renderAchievementsList();
    });

    $('translateMissingBtn').addEventListener('click', async () => {
      if (!state.activeGame || state.isTranslating) return;
      state.isTranslating = true;
      const btn = $('translateMissingBtn');
      btn.disabled = true;
      btn.textContent = t('detail.translatingBtn');
      try {
        const res = await invokeHost('translateGameAchievements', { appId: state.activeGame.appId });
        if (Array.isArray(res.achievements)) {
          state.activeAchievements = res.achievements;
        }
        updateTranslateButtonVisibility();
        renderAchievementsList();
        showToast(t('toast.translated', { count: res.translatedCount || 0 }), 'success');
      } catch (err) {
        showToast(t('toast.translateFail', { err: err.message }), 'error');
      } finally {
        state.isTranslating = false;
        btn.disabled = false;
        btn.textContent = t('detail.translateBtn');
      }
    });

    $('achFilterPills').addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      state.achFilter = btn.getAttribute('data-ach-filter') || 'all';
      updateAchFilterPillsUi();
      renderAchievementsList();
    });

    $('achSearchInput').addEventListener('input', (e) => {
      state.achSearch = e.target.value;
      $('clearAchSearchBtn').classList.toggle('hidden', !state.achSearch);
      renderAchievementsList();
    });

    $('clearAchSearchBtn').addEventListener('click', () => {
      state.achSearch = '';
      $('achSearchInput').value = '';
      $('clearAchSearchBtn').classList.add('hidden');
      renderAchievementsList();
    });

    $('achSortSelect').addEventListener('change', (e) => {
      state.achSort = e.target.value;
      renderAchievementsList();
    });

    $('showSecretsCheckbox').addEventListener('change', (e) => {
      state.showSecrets = e.target.checked;
      renderAchievementsList();
    });

    // Achievement Card Action Buttons
    $('achList').addEventListener('click', async (e) => {
      const revealEl = e.target.closest('[data-reveal-secret]');
      if (revealEl) {
        state.revealedSecrets.add(revealEl.getAttribute('data-reveal-secret'));
        renderAchievementsList();
        return;
      }

      const copyBtn = e.target.closest('[data-copy-en]');
      if (copyBtn) {
        const text = copyBtn.getAttribute('data-copy-en') || '';
        try {
          await navigator.clipboard.writeText(text);
          showToast(t('toast.copied', { text }), 'success', 1800);
        } catch {
          showToast(t('toast.copyFail'), 'error');
        }
        return;
      }

      const shBtn = e.target.closest('[data-guide-sh]');
      if (shBtn && state.activeGame) {
        const achName = shBtn.getAttribute('data-guide-sh') || '';
        invokeHost('openUrl', { url: `https://steamhunters.com/apps/${state.activeGame.appId}/achievements?q=${encodeURIComponent(achName)}` });
        return;
      }

      const steamBtn = e.target.closest('[data-guide-steam]');
      if (steamBtn && state.activeGame) {
        const achName = steamBtn.getAttribute('data-guide-steam') || '';
        invokeHost('openUrl', { url: `https://steamcommunity.com/app/${state.activeGame.appId}/guides/?searchText=${encodeURIComponent(achName)}` });
        return;
      }

      const gBtn = e.target.closest('[data-guide-google]');
      if (gBtn && state.activeGame) {
        const achName = gBtn.getAttribute('data-guide-google') || '';
        const gameName = state.activeGame.nameEn || state.activeGame.nameZh || '';
        const q = encodeURIComponent(`"${gameName}" "${achName}" steam achievement guide`);
        invokeHost('openUrl', { url: `https://www.google.com/search?q=${q}` });
        return;
      }

      const biliBtn = e.target.closest('[data-guide-bili]');
      if (biliBtn && state.activeGame) {
        const achName = biliBtn.getAttribute('data-guide-bili') || '';
        const gameName = state.activeGame.nameZh || state.activeGame.nameEn || '';
        const q = encodeURIComponent(`${gameName} ${achName} 成就 攻略`);
        invokeHost('openUrl', { url: `https://search.bilibili.com/all?keyword=${q}` });
      }
    });

    // Settings Modal
    $('settingsBtn').addEventListener('click', () => {
      $('settingsModal').classList.remove('hidden');
      loadTranslatorSettings();
    });
    $('translatorProviderSelect').addEventListener('change', updateTranslatorFieldsVisibility);
    $('saveTranslatorBtn').addEventListener('click', async () => {
      const btn = $('saveTranslatorBtn');
      btn.disabled = true;
      try {
        await invokeHost('saveTranslatorConfig', {
          provider: $('translatorProviderSelect').value,
          apiKey: $('translatorApiKeyInput').value.trim(),
          clearApiKey: false,
          baseUrl: $('translatorBaseUrlInput').value.trim(),
          model: $('translatorModelInput').value.trim(),
          targetLang: 'zh-CN'
        });
        await loadTranslatorSettings();
        showToast(t('toast.translatorSaved'), 'success');
      } catch (err) {
        showToast(err.message, 'error');
      } finally {
        btn.disabled = false;
      }
    });
    $('closeSettingsBtn').addEventListener('click', () => $('settingsModal').classList.add('hidden'));
    $('settingsModal').addEventListener('click', (e) => {
      if (e.target === $('settingsModal')) $('settingsModal').classList.add('hidden');
    });

    $('openCacheDirBtn').addEventListener('click', () => invokeHost('openCacheFolder'));

    $('hydrate20Btn').addEventListener('click', async () => {
      const btn = $('hydrate20Btn');
      btn.disabled = true;
      btn.textContent = t('settings.hydratingBtn');
      try {
        const res = await invokeHost('hydrateRecentGames', { count: 20 });
        if (res.games) state.games = res.games;
        renderLibraryAll();
        showToast(t('toast.hydrated', { count: res.hydratedCount || 0 }), 'success');
      } catch (err) {
        showToast(t('toast.hydrateFail', { err: err.message }), 'error');
      } finally {
        btn.disabled = false;
        btn.textContent = t('settings.hydrateBtn');
      }
    });

    $('clearCacheBtn').addEventListener('click', async () => {
      if (!confirm(t('confirm.clearCache'))) return;
      await invokeHost('clearCache');
      state.games = [];
      state.lastSyncUtc = '';
      $('settingsModal').classList.add('hidden');
      showLibraryView();
      renderProfileAndHeader();
      renderLibraryAll();
      showToast(t('toast.cacheCleared'), 'success');
    });

    $('logoutBtn').addEventListener('click', async () => {
      if (!confirm(t('confirm.logout'))) return;
      await invokeHost('logout');
      state.isConnected = false;
      state.hasCloudAuth = false;
      state.profile = null;
      state.games = [];
      state.lastSyncUtc = '';
      $('settingsModal').classList.add('hidden');
      showLoginView();
      showToast(t('toast.loggedOut'), 'success');
    });

    // Keyboard shortcuts
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape') {
        if (!$('gameContextMenu').classList.contains('hidden')) {
          hideContextMenu();
        } else if (!$('settingsModal').classList.contains('hidden')) {
          $('settingsModal').classList.add('hidden');
        } else if (!$('detailView').classList.contains('hidden')) {
          if (state.returnTab === 'local') showLocalGamesView();
          else if (state.returnTab === 'stats') showStatsView();
          else {
            showLibraryView();
            renderLibraryAll();
          }
        }
      }
    });
  }

  applyTheme(state.theme, false);
  bindEvents();
  bootstrap();
})();
