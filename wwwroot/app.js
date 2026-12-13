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
    appVersion: '1.2.0',
    platform: window.__SAH_PLATFORM || 'windows',
    supportsLocalGames: (window.__SAH_PLATFORM || 'windows') === 'windows',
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
    dismissedLostSignature: localStorage.getItem('sah_dismissed_lost_sig') || '',
    pendingUninstallRescan: false,
    activeTab: 'tracker', // tracker | local | stats
    returnTab: 'tracker',

    // Scroll memory & last-viewed highlight across Tracker / Local / Stats
    savedScrollY: { tracker: 0, local: 0, stats: 0, statsTimeline: 0, statsRarest: 0 },
    lastViewedAppId: 0,
    lastOpenedFromRecent: false,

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

    // Stats & Yearly Recap UI state
    statsData: null,
    statsLeftTab: 'perfect', // perfect | recent
    statsShowcaseTab: 'rarest', // rarest | playtime
    statsCollapsed: (() => {
      try { return JSON.parse(localStorage.getItem('sah_stats_collapsed') || '{}') || {}; }
      catch { return {}; }
    })(),
    selectedRecapYear: null,
    expandedRecapWallYears: new Set(),
    settingsTab: 'general', // general | help | about
    translatorConfig: null,

    // Game Detail UI state
    activeGame: null,
    activeAchievements: [],
    achLang: 'en', // ALWAYS resets to 'en' when opening a game!
    achFilter: 'all', // all | locked | unlocked | secret | rare
    achFilterUserTouched: false,
    achSort: 'lockedFirst',
    achLayout: localStorage.getItem('sah_ach_layout') === 'list' ? 'list' : 'grid',
    detailHeaderPinned: localStorage.getItem('sah_detail_header_pinned') === '1',
    achSearch: '',
    showSecrets: true,
    revealedSecrets: new Set(),
    isLoadingAch: false,
    translatingAppId: 0,
    autoTranslatedApps: new Set()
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
    applyPlatformCapabilities();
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
      applyDetailPinUi();
      renderAchievementsList();
    }
    if (state.activeTab === 'stats' && state.statsData) {
      renderStatsView(state.statsData);
    }
    applyStatsCollapsedUi();
    if (!$('settingsModal').classList.contains('hidden')) {
      renderSettingsHelpAndAbout();
    }
  }

  // WebView2-safe page scroll helpers (handles window / documentElement / body uniformly)
  function getPageScrollTop() {
    return window.scrollY || document.documentElement.scrollTop || document.body.scrollTop || 0;
  }

  function setPageScrollTop(y) {
    const val = Math.max(0, Number(y) || 0);
    window.scrollTo({ top: val, behavior: 'instant' });
    document.documentElement.scrollTop = val;
    document.body.scrollTop = val;
  }

  function saveCurrentTabScroll() {
    if (state.activeTab === 'local') {
      state.savedScrollY.local = getPageScrollTop();
    } else if (state.activeTab === 'stats') {
      state.savedScrollY.stats = getPageScrollTop();
      state.savedScrollY.statsTimeline = $('statsTimelineList')?.scrollTop || 0;
      state.savedScrollY.statsRarest = $('statsRarestList')?.scrollTop || 0;
    } else {
      state.savedScrollY.tracker = getPageScrollTop();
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
      if (msg) {
        $('syncStatusText').textContent = msg;
        const loginDetail = $('loginProgressDetail');
        if (loginDetail) loginDetail.textContent = msg;
      }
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

  function applyPlatformCapabilities() {
    const isAndroid = state.platform === 'android';
    const isIos = state.platform === 'ios';
    const isMobile = isAndroid || isIos;
    const supportsLocal = !!state.supportsLocalGames;

    document.body.classList.toggle('platform-mobile', isMobile);
    document.body.classList.toggle('platform-android', isAndroid);
    document.body.classList.toggle('no-local-games', !supportsLocal);

    const localNav = document.querySelector('#mainNavTabs .nav-tab[data-nav="local"]');
    if (localNav) localNav.classList.toggle('hidden', !supportsLocal);

    const installedPill = document.querySelector('#libraryFilterPills .pill[data-filter="installed"]');
    if (installedPill) installedPill.classList.toggle('hidden', !supportsLocal);

    if (!supportsLocal) {
      $('loginLocalHint')?.classList.add('hidden');
      $('localAccountsBox')?.classList.add('hidden');
      $('settingsLocalSwitchRow')?.classList.add('hidden');
      if (state.activeTab === 'local') state.activeTab = 'tracker';
      if (state.libraryFilter === 'installed') state.libraryFilter = 'all';
    }

    if (isMobile) {
      $('openLocalesDirBtn')?.classList.add('hidden');
      $('openCacheDirBtn')?.classList.add('hidden');
      const backBtn = $('backToLibraryBtn');
      if (backBtn) {
        backBtn.textContent = isChineseUi() ? '← 返回游戏库' : '← Back';
      }
    }
  }

  window.__sahHandleHardwareBack = function () {
    const modal = $('settingsModal');
    if (modal && !modal.classList.contains('hidden')) {
      modal.classList.add('hidden');
      return true;
    }
    const detail = $('detailView');
    if (detail && !detail.classList.contains('hidden')) {
      returnFromDetailView();
      return true;
    }
    if (state.activeTab !== 'tracker') {
      if (state.isConnected || state.games.length > 0) {
        showLibraryView();
      } else {
        showLoginView();
      }
      return true;
    }
    return false;
  };

  // --- Bootstrap ---
  async function bootstrap() {
    try {
      await window.I18n.init(invokeHost);
      renderLanguageSelector();
      applyPlatformCapabilities();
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
    if (data.appVersion) {
      state.appVersion = data.appVersion;
      const vBadge = $('settingsHeaderVersionBadge');
      if (vBadge) vBadge.textContent = `v${state.appVersion}`;
    }
    if (data.platform) state.platform = data.platform;
    if (typeof data.supportsLocalGames === 'boolean') {
      state.supportsLocalGames = data.supportsLocalGames;
    }
    applyPlatformCapabilities();

    state.isConnected = !!data.isConnected;
    state.hasCloudAuth = !!data.hasCloudAuth;
    state.authMode = data.authMode || 'local';
    state.profile = data.profile || null;
    state.lastSyncUtc = data.lastSyncUtc || '';
    state.cachePath = data.cachePath || '';
    state.localAccounts = state.supportsLocalGames && Array.isArray(data.localAccounts) ? data.localAccounts : [];
    state.games = Array.isArray(data.games) ? data.games : [];
    if (Array.isArray(data.installedGames)) {
      state.installedGames = state.supportsLocalGames ? data.installedGames : [];
    }

    $('navLocalCount').textContent = String(state.installedGames.length);
    if (state.supportsLocalGames && state.installedGames.length > 0) {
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
      if (state.supportsLocalGames) renderLocalLibraryAll();
      if (state.supportsLocalGames && state.activeTab === 'local') showLocalGamesView();
      else if (state.activeTab === 'stats') showStatsView();
      else showLibraryView();
    } else {
      if (state.supportsLocalGames && state.activeTab === 'local') {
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

  async function showStatsView({ skipReload = false } = {}) {
    state.activeTab = 'stats';
    state.activeGame = null;
    updateNavTabsUi();
    $('loginView').classList.add('hidden');
    $('libraryView').classList.add('hidden');
    $('localGamesView').classList.add('hidden');
    $('detailView').classList.add('hidden');
    $('statsView').classList.remove('hidden');
    applyStatsCollapsedUi();
    const signed = state.isConnected || state.games.length > 0;
    $('profilePill').classList.toggle('hidden', !signed);
    $('syncBtn').classList.toggle('hidden', !signed);
    $('settingsBtn').classList.remove('hidden');
    if (!skipReload || !state.statsData) {
      await loadAndRenderStats();
    }
  }

  function syncTopbarHeightVar() {
    const tb = document.querySelector('.topbar');
    if (tb) {
      document.documentElement.style.setProperty('--topbar-height', `${Math.round(tb.getBoundingClientRect().height)}px`);
    }
  }

  function applyDetailPinUi() {
    const pinned = !!state.detailHeaderPinned;
    const sticky = $('detailHeaderSticky');
    const btn = $('detailPinBtn');
    const label = $('detailPinLabel');
    if (sticky) sticky.classList.toggle('is-pinned', pinned);
    if (btn) {
      btn.classList.toggle('is-pinned', pinned);
      btn.setAttribute('aria-pressed', pinned ? 'true' : 'false');
    }
    if (label) {
      label.textContent = pinned ? t('detail.pinnedBtn') : t('detail.pinBtn');
    }
    if (pinned) syncTopbarHeightVar();
  }

  function applyAchLayoutUi() {
    const isList = state.achLayout === 'list';
    $('achList')?.classList.toggle('is-single-col', isList);
    $('achLayoutGridBtn')?.classList.toggle('active', !isList);
    $('achLayoutListBtn')?.classList.toggle('active', isList);
  }

  function showDetailView() {
    $('loginView').classList.add('hidden');
    $('libraryView').classList.add('hidden');
    $('localGamesView').classList.add('hidden');
    $('statsView').classList.add('hidden');
    $('detailView').classList.remove('hidden');
    syncTopbarHeightVar();
    applyDetailPinUi();
    applyAchLayoutUi();
    setPageScrollTop(0);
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
  function renderLibraryAll({ ensureAppId = 0 } = {}) {
    renderLostCompletionBanner();
    renderCloudUpgradeBanner();
    renderRecentSpotlight();
    updateFilterCounts();
    renderLibraryList({ ensureAppId });
  }

  function renderCloudUpgradeBanner() {
    const bar = $('cloudUpgradeBar');
    const shouldShow = state.isConnected && !state.hasCloudAuth && !state.cloudBannerDismissed;
    bar.classList.toggle('hidden', !shouldShow);
  }

  function getLostCompletionSignature(lostGames) {
    return lostGames
      .map((g) => `${g.appId}:${g.totalAchievements}`)
      .sort()
      .join('|');
  }

  function renderLostCompletionBanner() {
    const lost = state.games.filter((g) => !g.isIgnored && g.lostCompletionAlert);
    const banner = $('lostCompletionBanner');
    if (lost.length === 0) {
      banner.classList.add('hidden');
      return;
    }
    const sig = getLostCompletionSignature(lost);
    if (sig && sig === state.dismissedLostSignature) {
      banner.classList.add('hidden');
      return;
    }
    banner.dataset.lostSig = sig;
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
      const isLast = state.lastOpenedFromRecent && state.lastViewedAppId === g.appId;
      const cardCls = `${g.lostCompletionAlert ? 'is-alert' : (g.isCompleted100 ? 'is-complete' : '')} ${isLast ? 'is-last-viewed' : ''}`;
      const achText = t('card.achCountShort', { cur: g.currentAchievements, tot: g.totalAchievements });
      const ptText = formatPlaytime(g.minutesPlayed, true);
      const cover = g.headerImage || getSteamHeaderFallback(g.appId);
      return `
        <div class="recent-card ${cardCls}" data-open-game="${g.appId}" data-open-from="recent" data-ctx-appid="${g.appId}">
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
    const isLast = !state.lastOpenedFromRecent && state.lastViewedAppId === g.appId;
    const cardCls = `${g.lostCompletionAlert ? 'is-alert' : (g.isCompleted100 ? 'is-complete' : '')} ${g.isIgnored ? 'is-ignored' : ''} ${isLast ? 'is-last-viewed' : ''}`;
    const lastBadgeHtml = isLast ? `<span class="last-viewed-tag">${esc(t('badge.lastViewed'))}</span>` : '';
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
            <div class="game-title-row">
              <div class="game-title" title="${esc(getPrimaryGameTitle(g))}">${esc(getPrimaryGameTitle(g))}</div>
              ${lastBadgeHtml}
            </div>
            ${subTitle ? `<div class="game-en-sub" title="${esc(subTitle)}">${esc(subTitle)}</div>` : ''}
          </div>
          <div class="game-card-progress-wrap">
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

  function appendNextLibraryChunk(chunkSize = LIBRARY_CHUNK_SIZE) {
    const container = $('gamesContainer');
    const sentinel = $('libraryScrollSentinel');
    const total = state.filteredLibraryCache.length;
    if (state.renderedLibraryCount >= total) {
      if (sentinel) sentinel.classList.add('hidden');
      return;
    }

    const slice = state.filteredLibraryCache.slice(
      state.renderedLibraryCount,
      state.renderedLibraryCount + chunkSize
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

  function renderLibraryList({ ensureAppId = 0 } = {}) {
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

    let initialCount = LIBRARY_CHUNK_SIZE;
    if (ensureAppId) {
      const idx = games.findIndex((g) => g.appId === ensureAppId);
      if (idx >= initialCount) {
        initialCount = Math.min(games.length, idx + LIBRARY_CHUNK_SIZE);
      }
    }
    appendNextLibraryChunk(initialCount);
  }

  function highlightAndRestoreCard(containerEl, attrName, targetVal, savedScroll) {
    requestAnimationFrame(() => {
      setPageScrollTop(savedScroll);
      if (!containerEl || !targetVal) return;
      const targetStr = String(targetVal);
      let targetEl = null;
      for (const el of containerEl.querySelectorAll(`[${attrName}]`)) {
        if (el.getAttribute(attrName) === targetStr) {
          targetEl = el;
          break;
        }
      }
      if (!targetEl) return;

      const rect = targetEl.getBoundingClientRect();
      const vh = window.innerHeight || document.documentElement.clientHeight;
      if (rect.bottom < 80 || rect.top > vh - 40) {
        targetEl.scrollIntoView({ block: 'center', behavior: 'instant' });
      }
      targetEl.classList.remove('focus-arrive');
      void targetEl.offsetWidth;
      targetEl.classList.add('focus-arrive');
    });
  }

  function returnFromDetailView() {
    if (state.returnTab === 'local') {
      showLocalGamesView();
      highlightAndRestoreCard($('localGamesGrid'), 'data-ctx-appid', state.lastViewedAppId, state.savedScrollY.local);
    } else if (state.returnTab === 'stats') {
      const savedY = state.savedScrollY.stats || 0;
      const savedTl = state.savedScrollY.statsTimeline || 0;
      const savedRl = state.savedScrollY.statsRarest || 0;
      showStatsView({ skipReload: true });
      const applyStatsScroll = () => {
        setPageScrollTop(savedY);
        const tl = $('statsTimelineList');
        const rl = $('statsRarestList');
        if (tl) tl.scrollTop = savedTl;
        if (rl) rl.scrollTop = savedRl;
      };
      applyStatsScroll();
      requestAnimationFrame(() => {
        applyStatsScroll();
        requestAnimationFrame(applyStatsScroll);
      });
    } else {
      showLibraryView();
      renderLibraryAll({ ensureAppId: state.lastOpenedFromRecent ? 0 : state.lastViewedAppId });
      highlightAndRestoreCard(
        state.lastOpenedFromRecent ? $('recentGrid') : $('gamesContainer'),
        'data-open-game',
        state.lastViewedAppId,
        state.savedScrollY.tracker
      );
    }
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
      const isLastLocal = state.lastViewedAppId === loc.appId;
      const cardCls = `${game?.lostCompletionAlert ? 'is-alert' : (isComplete ? 'is-complete' : '')} ${isLastLocal ? 'is-last-viewed' : ''}`;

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
                ${isLastLocal ? `<span class="last-viewed-tag">${esc(t('badge.lastViewed'))}</span>` : ''}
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
  async function openGameDetail(appId, forceRefresh = false, fallbackLocal = null, openedFromRecent = false) {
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
      saveCurrentTabScroll();
      state.returnTab = state.activeTab;
      state.lastViewedAppId = id;
      state.lastOpenedFromRecent = !!openedFromRecent;
    }
    state.activeGame = game;
    state.activeAchievements = [];

    // ALWAYS default to English when opening a game; smart default to Locked for incomplete games
    if (!forceRefresh) {
      state.achLang = 'en';
      state.achFilterUserTouched = false;
      const hasLockedHint = !game.isCompleted100 &&
        game.totalAchievements > 0 &&
        game.currentAchievements < game.totalAchievements;
      state.achFilter = hasLockedHint ? 'locked' : 'all';
      state.achSearch = '';
      state.revealedSecrets.clear();
      $('achSearchInput').value = '';
      $('clearAchSearchBtn').classList.add('hidden');
      $('autoTranslatingBadge')?.classList.add('hidden');
      updateLangButtonsUi();
      updateAchFilterPillsUi();
    } else {
      state.autoTranslatedApps.delete(id);
    }

    showDetailView();
    renderDetailHero();
    setAchLoading(true);
    const refreshBtn = $('detailRefreshBtn');
    if (forceRefresh && refreshBtn) {
      refreshBtn.classList.add('is-spinning');
      refreshBtn.disabled = true;
    }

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
      if (!forceRefresh && !state.achFilterUserTouched) {
        const lockedCount = state.activeAchievements.filter((a) => !a.isUnlocked).length;
        state.achFilter = (!state.activeGame.isCompleted100 && lockedCount > 0) ? 'locked' : 'all';
        updateAchFilterPillsUi();
      }
      renderDetailHero();
      updateAchCounts();
      renderAchievementsList();
      if (state.achLang === 'zh' || state.achLang === 'both') {
        autoTranslateActiveGameIfNeeded();
      }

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
      if (refreshBtn) {
        refreshBtn.classList.remove('is-spinning');
        refreshBtn.disabled = false;
      }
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

    const installedMatch = state.supportsLocalGames ? findInstalledMatchForGame(g) : null;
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

    const launchBtn = $('detailLaunchBtn');
    launchBtn.classList.toggle('hidden', !installedMatch);
    const uninstallBtn = $('detailUninstallBtn');
    if (uninstallBtn) uninstallBtn.classList.toggle('hidden', !installedMatch);
  }

  function formatShortDate(iso) {
    if (!iso || iso.startsWith('0001-')) return '';
    const d = new Date(iso);
    if (Number.isNaN(d.getTime()) || d.getFullYear() < 1990) return '';
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    return `${y}/${m}/${day}`;
  }

  function formatMonthName(m, zh) {
    if (!m || m < 1 || m > 12) return '--';
    if (zh) return `${m} 月`;
    return ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][m - 1];
  }

  // --- Stats Dashboard, 100% Trophy Hall & Yearly Recaps ---
  function applyStatsCollapsedUi() {
    document.querySelectorAll('[data-stats-panel]').forEach((panel) => {
      const key = panel.getAttribute('data-stats-panel');
      if (!key) return;
      const collapsed = !!state.statsCollapsed[key];
      panel.classList.toggle('is-collapsed', collapsed);
      const btn = panel.querySelector(`[data-collapse-stats="${key}"]`);
      if (btn) {
        btn.textContent = collapsed ? t('recent.expand') : t('recent.collapse');
        btn.setAttribute('aria-expanded', collapsed ? 'false' : 'true');
      }
    });
  }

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
    applyStatsCollapsedUi();
    const zh = isChineseUi();
    const totalHrs = Math.round((s.totalMinutesPlayed || 0) / 60).toLocaleString();

    const hydrateBtn = $('hydrateMissingStatsBtn');
    if (hydrateBtn) {
      const missing = s.uncachedPlayedGamesCount || 0;
      hydrateBtn.classList.toggle('hidden', missing <= 0);
      hydrateBtn.textContent = zh
        ? `⚡ 补齐未缓存明细 (${missing})`
        : `⚡ Cache Missing Details (${missing})`;
    }

    const perfectCount = Number(s.perfectGames || 0);
    const nextMs = Number(s.nextPerfectMilestone || 0);
    const toNext = Math.max(0, nextMs - perfectCount);
    const perfectSub = nextMs > perfectCount
      ? (zh
        ? `资料有效 ${s.eligiblePerfectGames || 0} · 受限 ${s.profileLimitedPerfectGames || 0} · 距 ${nextMs} 差 ${toNext} 款`
        : `${s.eligiblePerfectGames || 0} eligible · ${s.profileLimitedPerfectGames || 0} limited · ${toNext} to ${nextMs}`)
      : t('stats.kpiPerfectSub', { eligible: s.eligiblePerfectGames || 0, limited: s.profileLimitedPerfectGames || 0 });

    $('statsKpiGrid').innerHTML = `
      <div class="kpi-card">
        <div class="kpi-label">${esc(t('stats.kpiPerfect'))}</div>
        <div class="kpi-value gold">🏆 ${perfectCount.toLocaleString()}</div>
        <div class="kpi-sub">${esc(perfectSub)}</div>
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
      const shortLabel = (m.monthKey || '').slice(2);
      return `
        <div class="month-col" title="${esc(m.monthKey)}: ${m.count}">
          <span class="month-count">${m.count > 0 ? m.count : ''}</span>
          <div class="month-bar-wrap">
            <div class="month-bar-fill" style="height:${m.count > 0 ? pct : 2}%;opacity:${m.count > 0 ? 1 : 0.25}"></div>
          </div>
          <span class="month-label">${esc(shortLabel)}</span>
        </div>
      `;
    }).join('');

    renderStatsLeftPanel(s);
    renderStatsRightPanel(s);
    renderYearlyRecapSection(s);
  }

  function renderStatsLeftPanel(s) {
    if (!s) return;
    const zh = isChineseUi();
    const tab = state.statsLeftTab || 'perfect';
    document.querySelectorAll('#statsLeftToggle .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-left-tab') === tab);
    });

    const heading = $('statsLeftHeading');
    const hint = $('statsPerfectCountHint');
    const container = $('statsTimelineList');

    if (tab === 'perfect') {
      const completed = Array.isArray(s.completedTimeline) ? s.completedTimeline : [];
      if (heading) heading.textContent = t('stats.perfectTitle');
      if (hint) hint.textContent = zh ? `共 ${completed.length} 款` : `${completed.length} total`;
      if (completed.length === 0) {
        container.innerHTML = `<div class="empty-state" style="padding:26px 12px;"><p>${zh ? '暂无 100% 全成就游戏。' : 'No 100% Perfect games yet.'}</p></div>`;
        return;
      }
      container.innerHTML = completed.map((g) => {
        const gTitle = zh ? (g.nameZh || g.nameEn || `App ${g.appId}`) : (g.nameEn || g.nameZh || `App ${g.appId}`);
        const dateStr = formatShortDate(g.completedAtUtc) || (zh ? '未知日期' : 'Unknown');
        const ptStr = formatPlaytime(g.minutesPlayed, true);
        return `
          <div class="timeline-row" data-stats-open="${g.appId}">
            <img class="timeline-icon" style="width:74px;height:36px;" src="${esc(g.headerImage || getSteamHeaderFallback(g.appId))}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="timeline-info">
              <div class="timeline-ach" title="${esc(gTitle)}">${esc(gTitle)}</div>
              <div class="timeline-sub-meta">
                <span>${g.totalAchievements || 0} ${esc(t('detail.achLabel'))}</span>
                ${ptStr ? `<span>· ⏱️ ${esc(ptStr)}</span>` : ''}
                ${g.isProfileLimited ? `<span class="platform-tag">${esc(t('badge.profileLimited'))}</span>` : ''}
              </div>
            </div>
            <div class="timeline-right">
              <span class="perfect-pill">★ 100%</span>
              <span class="timeline-time">${esc(dateStr)}</span>
            </div>
          </div>
        `;
      }).join('');
      return;
    }

    const recent = Array.isArray(s.recentUnlocks) ? s.recentUnlocks : [];
    if (heading) heading.textContent = t('stats.timelineTitle');
    if (hint) hint.textContent = zh ? `最近 ${recent.length} 条` : `Latest ${recent.length}`;
    if (recent.length === 0) {
      container.innerHTML = `<div class="empty-state" style="padding:26px 12px;"><p>${esc(t('stats.timelineEmpty'))}</p></div>`;
      return;
    }
    container.innerHTML = recent.map((item) => {
      const gameName = zh ? (item.gameNameZh || item.gameNameEn || `App ${item.appId}`) : (item.gameNameEn || item.gameNameZh || `App ${item.appId}`);
      const achName = zh ? (item.achNameZh || item.achNameEn || item.apiName) : (item.achNameEn || item.achNameZh || item.apiName);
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
            ${item.timeUnlockedUtc ? `<span class="timeline-time">${esc(formatDateTime(item.timeUnlockedUtc))}</span>` : ''}
            ${rarityHtml}
          </div>
        </div>
      `;
    }).join('');
  }

  function renderStatsRightPanel(s) {
    if (!s) return;
    const zh = isChineseUi();
    const tab = state.statsShowcaseTab || 'rarest';
    document.querySelectorAll('#statsShowcaseToggle .seg-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-showcase') === tab);
    });
    const heading = $('statsShowcaseHeading');
    if (heading) heading.textContent = tab === 'playtime' ? t('stats.topPlayedTitle') : t('stats.rarestTitle');

    const container = $('statsRarestList');
    if (tab === 'playtime') {
      const topPlayed = Array.isArray(s.topPlayedAllTime) ? s.topPlayedAllTime : [];
      if (topPlayed.length === 0) {
        container.innerHTML = `<div class="empty-state" style="padding:26px 12px;"><p>${zh ? '暂无游玩时长数据。' : 'No playtime data yet.'}</p></div>`;
        return;
      }
      const maxMins = Math.max(1, topPlayed[0].minutesPlayed || 1);
      container.innerHTML = topPlayed.map((g, idx) => {
        const gTitle = zh ? (g.nameZh || g.nameEn || `App ${g.appId}`) : (g.nameEn || g.nameZh || `App ${g.appId}`);
        const pct = Math.max(4, Math.round(((g.minutesPlayed || 0) / maxMins) * 100));
        return `
          <div class="timeline-row" data-stats-open="${g.appId}">
            <img class="timeline-icon" style="width:74px;height:36px;" src="${esc(g.headerImage || getSteamHeaderFallback(g.appId))}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
            <div class="timeline-info">
              <div class="timeline-ach">#${idx + 1} ${esc(gTitle)}</div>
              <div class="playtime-bar-mini"><div class="playtime-bar-mini-fill" style="width:${pct}%"></div></div>
            </div>
            <div class="timeline-right">
              <span style="font-size:12.5px;font-weight:700;color:var(--steam-cyan);">⏱️ ${esc(formatPlaytime(g.minutesPlayed, false))}</span>
              <span class="timeline-time">${g.isCompleted100 ? '★ 100%' : `${Math.round(g.progressPercentage || 0)}%`}</span>
            </div>
          </div>
        `;
      }).join('');
      return;
    }

    const rarest = Array.isArray(s.rarestUnlocks) ? s.rarestUnlocks : [];
    if (rarest.length === 0) {
      container.innerHTML = `<div class="empty-state" style="padding:26px 12px;"><p>${esc(t('stats.rarestEmpty'))}</p></div>`;
      return;
    }
    container.innerHTML = rarest.map((item) => {
      const gameName = zh ? (item.gameNameZh || item.gameNameEn || `App ${item.appId}`) : (item.gameNameEn || item.gameNameZh || `App ${item.appId}`);
      const achName = zh ? (item.achNameZh || item.achNameEn || item.apiName) : (item.achNameEn || item.achNameZh || item.apiName);
      return `
        <div class="timeline-row" data-stats-open="${item.appId}">
          <img class="timeline-icon" src="${esc(item.iconUrl || item.gameHeaderImage || 'app-icon.png')}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
          <div class="timeline-info">
            <div class="timeline-ach" title="${esc(achName)}">${esc(achName)}</div>
            <div class="timeline-game" title="${esc(gameName)}">${esc(gameName)}</div>
          </div>
          <div class="timeline-right">
            <span class="status-badge ${item.rarityPercentage < 10 ? 'badge-rare' : 'badge-incomplete'}">${item.rarityPercentage < 10 ? '💎' : '📊'} ${item.rarityPercentage.toFixed(1)}%</span>
            ${item.timeUnlockedUtc ? `<span class="timeline-time">${esc(formatShortDate(item.timeUnlockedUtc))}</span>` : ''}
          </div>
        </div>
      `;
    }).join('');
  }

  function renderYearlyRecapSection(s) {
    const zh = isChineseUi();
    const recaps = Array.isArray(s?.yearlyRecaps) ? s.yearlyRecaps : [];
    const pillsEl = $('yearlyPills');
    const bodyEl = $('yearlyRecapBody');
    const exportBtn = $('exportYearPngBtn');
    if (!pillsEl || !bodyEl) return;

    if (recaps.length === 0) {
      pillsEl.innerHTML = '';
      if (exportBtn) exportBtn.classList.add('hidden');
      bodyEl.innerHTML = `<div class="empty-state" style="padding:28px 12px;"><p>${zh ? '暂无年度统计数据，打开游戏详情或点击「补齐未缓存明细」即可生成历年年度总结。' : 'No yearly recap data yet.'}</p></div>`;
      return;
    }

    if (exportBtn) exportBtn.classList.remove('hidden');
    if (!state.selectedRecapYear || !recaps.some((r) => r.year === state.selectedRecapYear)) {
      state.selectedRecapYear = recaps[0].year;
    }

    pillsEl.innerHTML = recaps.map((r) =>
      `<button class="year-pill ${r.year === state.selectedRecapYear ? 'active' : ''}" data-recap-year="${r.year}">${r.year}</button>`
    ).join('');

    const rec = recaps.find((r) => r.year === state.selectedRecapYear) || recaps[0];
    const p = state.profile;
    const gamerName = p ? (p.personaName || p.steamId64 || 'Steam Player') : 'Steam Player';
    const gamerAvatar = p?.avatarUrl || 'app-icon.png';

    const yearHours = Math.round((rec.estimatedMinutesPlayed || 0) / 60);
    const monthsArr = Array.isArray(rec.monthlyCounts) && rec.monthlyCounts.length === 12
      ? rec.monthlyCounts
      : new Array(12).fill(0);
    const maxM = Math.max(1, ...monthsArr);
    const monthShortLabels = zh
      ? ['1', '2', '3', '4', '5', '6', '7', '8', '9', '10', '11', '12']
      : ['J', 'F', 'M', 'A', 'M', 'J', 'J', 'A', 'S', 'O', 'N', 'D'];

    const completedList = Array.isArray(rec.completedGames) ? rec.completedGames : [];
    const coverPreview = completedList.slice(0, 4);
    const extraCovers = Math.max(0, completedList.length - coverPreview.length);

    const rarest = rec.rarestUnlock;
    const rarestName = rarest ? (zh ? (rarest.achNameZh || rarest.achNameEn) : (rarest.achNameEn || rarest.achNameZh)) : '';
    const rarestGame = rarest ? (zh ? (rarest.gameNameZh || rarest.gameNameEn) : (rarest.gameNameEn || rarest.gameNameZh)) : '';

    const topAch = rec.topAchievementsGame;
    const topAchName = topAch ? (zh ? (topAch.nameZh || topAch.nameEn) : (topAch.nameEn || topAch.nameZh)) : '';

    const topPlayed = Array.isArray(rec.topPlayedGames) ? rec.topPlayedGames : [];
    const maxTopMins = topPlayed.length > 0 ? Math.max(1, topPlayed[0].minutesPlayed || 1) : 1;

    const wallExpanded = state.expandedRecapWallYears.has(rec.year);
    const wallItems = wallExpanded ? completedList : completedList.slice(0, 8);

    bodyEl.innerHTML = `
      <div class="yearly-hero-grid">
        <div class="yearly-hero-card">
          <div class="yearly-hero-top">
            <div class="yearly-hero-user">
              <img class="yearly-hero-avatar" src="${esc(gamerAvatar)}" alt="" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
              <div>
                <div style="font-weight:800;font-size:15px;">${esc(gamerName)}</div>
                <div style="font-size:11.5px;color:var(--text-muted);">${zh ? `Steam 成就猎人 · ${rec.year} 年度战绩` : `Steam Achievement Hunter · ${rec.year} Recap`}</div>
              </div>
            </div>
            <div class="yearly-hero-badge">My ${rec.year} on Steam</div>
          </div>

          <div class="yearly-bento-grid">
            <div class="yearly-bento-cell is-primary">
              <div class="yearly-bento-label">${zh ? '年度解锁成就数' : 'Achievements Unlocked'}</div>
              <div class="yearly-bento-value cyan">${Number(rec.achievementsUnlocked || 0).toLocaleString()} 🏆</div>
              <div class="yearly-bento-note">${zh ? `共活跃于 ${rec.gamesPlayedCount || 0} 款游戏` : `Across ${rec.gamesPlayedCount || 0} games played`}</div>
            </div>

            <div class="yearly-bento-cell">
              <div class="yearly-bento-label">${zh ? '年度达成全成就' : 'Perfect Games (100%)'}</div>
              <div class="yearly-bento-value gold">★ ${rec.perfectCompleted || 0}</div>
              ${coverPreview.length > 0 ? `
                <div class="yearly-cover-strip">
                  ${coverPreview.map((g) => `<img class="yearly-cover-mini" data-stats-open="${g.appId}" src="${esc(g.headerImage || getSteamHeaderFallback(g.appId))}" title="${esc(zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh))}" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />`).join('')}
                  ${extraCovers > 0 ? `<span class="yearly-cover-more">+${extraCovers}</span>` : ''}
                </div>
              ` : `<div class="yearly-bento-note">${zh ? '该年暂无 100% 记录' : 'No completions recorded'}</div>`}
            </div>

            <div class="yearly-bento-cell">
              <div class="yearly-bento-label">${zh ? '1~12 月解锁分布' : 'Monthly Breakdown'}</div>
              <div class="yearly-mini-bars">
                ${monthsArr.map((c, idx) => {
                  const h = c > 0 ? Math.max(14, Math.round((c / maxM) * 100)) : 8;
                  const isPeak = (idx + 1) === rec.busiestMonth && c > 0;
                  return `<div class="yearly-mini-col ${isPeak ? 'is-peak' : ''}" title="${esc(formatMonthName(idx + 1, zh))}: ${c}">
                    <div class="yearly-mini-fill" style="height:${h}%;opacity:${c > 0 ? 1 : 0.2}"></div>
                    <span class="yearly-mini-lbl">${monthShortLabels[idx]}</span>
                  </div>`;
                }).join('')}
              </div>
            </div>

            <div class="yearly-bento-cell">
              <div class="yearly-bento-label">${zh ? '年度游玩时长' : 'Playtime Logged'}</div>
              <div class="yearly-bento-value">⏱️ ${yearHours.toLocaleString()} ${zh ? '小时' : 'hrs'}</div>
              <div class="yearly-bento-note">${zh ? '按当年全成就/活跃游戏累计时长统计' : 'From games completed or active this year'}</div>
            </div>
          </div>
        </div>

        <div class="yearly-highlights-grid">
          <div class="yearly-highlight-tile">
            <div class="yearly-hl-kicker">🔥 ${zh ? '最肝月份' : 'Busiest Month'}</div>
            <div class="yearly-hl-big">${esc(formatMonthName(rec.busiestMonth, zh))}</div>
            <div class="yearly-hl-sub">${rec.busiestMonthCount > 0 ? (zh ? `单月狂解 ${rec.busiestMonthCount} 个成就` : `${rec.busiestMonthCount} achievements unlocked`) : '--'}</div>
          </div>

          <div class="yearly-highlight-tile">
            <div class="yearly-hl-kicker">⚡ ${zh ? '最长连续解锁' : 'Longest Streak'}</div>
            <div class="yearly-hl-big">${rec.longestStreakDays || 0} ${zh ? '天' : 'days'}</div>
            <div class="yearly-hl-sub">${zh ? '连续每日不断档解锁成就纪录' : 'Consecutive days with unlocks'}</div>
          </div>

          <div class="yearly-highlight-tile ${rarest ? 'clickable' : ''}" ${rarest ? `data-stats-open="${rarest.appId}"` : ''}>
            <div class="yearly-hl-kicker">💎 ${zh ? '年度最稀有成就' : 'Rarest Unlock'}</div>
            <div class="yearly-hl-big">${rarest ? `${Number(rarest.rarityPercentage || 0).toFixed(1)}%` : '--'}</div>
            ${rarest ? `
              <div class="yearly-hl-game">
                <img src="${esc(rarest.iconUrl || rarest.gameHeaderImage || 'app-icon.png')}" alt="" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                <div class="yearly-hl-sub"><strong>${esc(rarestName)}</strong><br/>${esc(rarestGame)}</div>
              </div>
            ` : `<div class="yearly-hl-sub">--</div>`}
          </div>

          <div class="yearly-highlight-tile ${topAch ? 'clickable' : ''}" ${topAch ? `data-stats-open="${topAch.appId}"` : ''}>
            <div class="yearly-hl-kicker">🏆 ${zh ? '年度成就贡献王' : 'Top Achievements Game'}</div>
            <div class="yearly-hl-big">${topAch ? `+${topAch.achievementsInYear}` : '--'}</div>
            ${topAch ? `
              <div class="yearly-hl-game">
                <img src="${esc(topAch.headerImage || getSteamHeaderFallback(topAch.appId))}" alt="" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                <div class="yearly-hl-sub"><strong>${esc(topAchName)}</strong><br/>${topAch.isCompleted100 ? (zh ? '★ 已达成 100% 全成就' : '★ 100% Perfect') : (zh ? `当年解锁 ${topAch.achievementsInYear} 个` : `${topAch.achievementsInYear} unlocked`)}</div>
              </div>
            ` : `<div class="yearly-hl-sub">--</div>`}
          </div>
        </div>
      </div>

      <div class="yearly-details-grid">
        <div class="yearly-subpanel">
          <h3>
            <span>⏱️ ${zh ? `${rec.year} 游玩时长 Top 5` : `${rec.year} Most Played Top 5`}</span>
            <span class="section-hint">${topPlayed.length} ${zh ? '款' : 'games'}</span>
          </h3>
          ${topPlayed.length === 0
            ? `<div class="empty-state" style="padding:20px 8px;"><p>${zh ? '该年暂无时长记录' : 'No playtime recorded'}</p></div>`
            : topPlayed.map((g, i) => {
                const name = zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh);
                const pct = Math.max(5, Math.round(((g.minutesPlayed || 0) / maxTopMins) * 100));
                return `
                  <div class="timeline-row" data-stats-open="${g.appId}">
                    <img class="timeline-icon" style="width:70px;height:34px;" src="${esc(g.headerImage || getSteamHeaderFallback(g.appId))}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                    <div class="timeline-info">
                      <div class="timeline-ach">#${i + 1} ${esc(name)}</div>
                      <div class="playtime-bar-mini"><div class="playtime-bar-mini-fill" style="width:${pct}%"></div></div>
                    </div>
                    <div class="timeline-right">
                      <span style="font-size:12.5px;font-weight:700;color:var(--steam-cyan);">${esc(formatPlaytime(g.minutesPlayed, true))}</span>
                      <span class="timeline-time">${g.isCompleted100 ? '★ 100%' : `${Math.round(g.progressPercentage || 0)}%`}</span>
                    </div>
                  </div>
                `;
              }).join('')}
        </div>

        <div class="yearly-subpanel">
          <h3>
            <span>🏆 ${zh ? `${rec.year} 全成就封面墙` : `${rec.year} Perfect Trophy Wall`}</span>
            <span class="section-hint">${completedList.length} ${zh ? '款' : 'Perfects'}</span>
          </h3>
          ${completedList.length === 0
            ? `<div class="empty-state" style="padding:20px 8px;"><p>${zh ? '该年暂无全成就游戏' : 'No 100% games in this year'}</p></div>`
            : `
              <div class="yearly-wall-grid">
                ${wallItems.map((g) => {
                  const name = zh ? (g.nameZh || g.nameEn) : (g.nameEn || g.nameZh);
                  return `
                    <div class="yearly-wall-card" data-stats-open="${g.appId}" title="${esc(name)}">
                      <div class="yearly-wall-thumb-wrap">
                        <img src="${esc(g.headerImage || getSteamHeaderFallback(g.appId))}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.src='app-icon.png'" />
                        <span class="yearly-wall-star-dot">★</span>
                      </div>
                      <div class="yearly-wall-name">${esc(name)}</div>
                      <div class="yearly-wall-date">${esc(formatShortDate(g.completedAtUtc))}</div>
                    </div>
                  `;
                }).join('')}
              </div>
              ${completedList.length > 8 ? `
                <button class="btn btn-ghost btn-sm" data-toggle-wall-year="${rec.year}" style="align-self:center;margin-top:auto;">
                  ${wallExpanded
                    ? (zh ? '收起封面墙' : 'Show Less')
                    : (zh ? `展开全部 ${completedList.length} 款全成就游戏` : `Show All ${completedList.length} Perfect Games`)}
                </button>
              ` : ''}
            `}
        </div>
      </div>
    `;
  }

  async function exportYearlyRecapPng() {
    const recaps = Array.isArray(state.statsData?.yearlyRecaps) ? state.statsData.yearlyRecaps : [];
    const rec = recaps.find((r) => r.year === state.selectedRecapYear) || recaps[0];
    if (!rec) return;

    const zh = isChineseUi();
    const W = 1200;
    const H = 680;
    const canvas = document.createElement('canvas');
    canvas.width = W;
    canvas.height = H;
    const ctx = canvas.getContext('2d');

    const roundRect = (x, y, w, h, r) => {
      ctx.beginPath();
      ctx.moveTo(x + r, y);
      ctx.arcTo(x + w, y, x + w, y + h, r);
      ctx.arcTo(x + w, y + h, x, y + h, r);
      ctx.arcTo(x, y + h, x, y, r);
      ctx.arcTo(x, y, x + w, y, r);
      ctx.closePath();
    };

    const bg = ctx.createLinearGradient(0, 0, W, H);
    bg.addColorStop(0, '#09121e');
    bg.addColorStop(0.5, '#0f1f33');
    bg.addColorStop(1, '#08101a');
    ctx.fillStyle = bg;
    ctx.fillRect(0, 0, W, H);

    const glow = ctx.createRadialGradient(260, 120, 20, 260, 120, 440);
    glow.addColorStop(0, 'rgba(56, 189, 248, 0.18)');
    glow.addColorStop(1, 'rgba(26, 159, 255, 0)');
    ctx.fillStyle = glow;
    ctx.fillRect(0, 0, W, H);

    roundRect(28, 28, W - 56, H - 56, 24);
    ctx.strokeStyle = 'rgba(102, 192, 244, 0.36)';
    ctx.lineWidth = 2;
    ctx.stroke();

    const gamerName = state.profile?.personaName || state.profile?.steamId64 || 'Steam Player';
    ctx.fillStyle = '#f7c948';
    ctx.font = 'bold 34px "Segoe UI", sans-serif';
    ctx.fillText('★', 64, 96);
    ctx.fillStyle = '#eaf3fc';
    ctx.font = 'bold 30px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(gamerName, 108, 84);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? 'Steam 成就猎人 · 年度战绩总结' : 'Steam Achievement Hunter · Year in Review', 108, 108);

    ctx.fillStyle = '#66c0f4';
    ctx.font = 'bold 34px "Segoe UI", sans-serif';
    ctx.textAlign = 'right';
    ctx.fillText(`My ${rec.year} on Steam`, W - 64, 96);
    ctx.textAlign = 'left';

    const drawCard = (x, y, w, h, highlight = false) => {
      roundRect(x, y, w, h, 16);
      ctx.fillStyle = 'rgba(16, 29, 44, 0.94)';
      ctx.fill();
      ctx.strokeStyle = highlight ? 'rgba(102, 192, 244, 0.58)' : 'rgba(255, 255, 255, 0.09)';
      ctx.lineWidth = highlight ? 2 : 1;
      ctx.stroke();
    };

    // Row 1: 3 Big Cards
    drawCard(56, 146, 354, 190, true);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '16px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '年度解锁成就数' : 'Achievements Unlocked', 82, 184);
    ctx.fillStyle = '#66c0f4';
    ctx.font = 'bold 52px "Segoe UI", sans-serif';
    ctx.fillText(`${Number(rec.achievementsUnlocked || 0).toLocaleString()}`, 82, 254);
    ctx.fillStyle = '#a3bfd9';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? `活跃于 ${rec.gamesPlayedCount || 0} 款游戏` : `Across ${rec.gamesPlayedCount || 0} games played`, 82, 304);

    drawCard(428, 146, 354, 190);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '16px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '年度达成全成就' : 'Perfect Games (100%)', 454, 184);
    ctx.fillStyle = '#f7c948';
    ctx.font = 'bold 52px "Segoe UI", sans-serif';
    ctx.fillText(`★ ${rec.perfectCompleted || 0}`, 454, 256);
    ctx.fillStyle = '#a3bfd9';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    const hrs = Math.round((rec.estimatedMinutesPlayed || 0) / 60);
    ctx.fillText(zh ? `累计游玩 ${hrs.toLocaleString()} 小时` : `${hrs.toLocaleString()} hours played`, 454, 304);

    drawCard(800, 146, 344, 190);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '16px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '月度解锁曲线 (1-12月)' : 'Monthly Activity (Jan-Dec)', 826, 184);
    const monthsArr = Array.isArray(rec.monthlyCounts) && rec.monthlyCounts.length === 12 ? rec.monthlyCounts : new Array(12).fill(0);
    const maxM = Math.max(1, ...monthsArr);
    for (let i = 0; i < 12; i++) {
      const bx = 826 + i * 24.5;
      const maxH = 88;
      const bh = monthsArr[i] > 0 ? Math.max(8, Math.round((monthsArr[i] / maxM) * maxH)) : 5;
      ctx.fillStyle = (i + 1) === rec.busiestMonth && monthsArr[i] > 0 ? '#38bdf8' : (monthsArr[i] > 0 ? '#1a9fff' : 'rgba(255,255,255,0.12)');
      roundRect(bx, 310 - bh, 16, bh, 3);
      ctx.fill();
    }

    // Row 2: 4 Highlight Cards
    const truncate = (str, n) => (str && str.length > n ? str.slice(0, n - 1) + '…' : (str || '--'));

    drawCard(56, 358, 256, 215);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '🔥 最肝月份' : '🔥 Busiest Month', 78, 396);
    ctx.fillStyle = '#66c0f4';
    ctx.font = 'bold 38px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(formatMonthName(rec.busiestMonth, zh), 78, 462);
    ctx.fillStyle = '#a3bfd9';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? `单月解锁 ${rec.busiestMonthCount || 0} 个` : `${rec.busiestMonthCount || 0} unlocked`, 78, 520);

    drawCard(330, 358, 256, 215);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '⚡ 最长连续解锁' : '⚡ Longest Streak', 352, 396);
    ctx.fillStyle = '#66c0f4';
    ctx.font = 'bold 38px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(`${rec.longestStreakDays || 0} ${zh ? '天' : 'days'}`, 352, 462);
    ctx.fillStyle = '#a3bfd9';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '连续每日解锁纪录' : 'Consecutive unlock days', 352, 520);

    drawCard(604, 358, 260, 215);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '💎 年度最稀有成就' : '💎 Rarest Unlock', 626, 396);
    ctx.fillStyle = '#c084fc';
    ctx.font = 'bold 36px "Segoe UI", sans-serif';
    ctx.fillText(rec.rarestUnlock ? `${Number(rec.rarestUnlock.rarityPercentage || 0).toFixed(1)}%` : '--', 626, 456);
    ctx.fillStyle = '#eaf3fc';
    ctx.font = 'bold 15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    const rName = rec.rarestUnlock ? (zh ? (rec.rarestUnlock.achNameZh || rec.rarestUnlock.achNameEn) : (rec.rarestUnlock.achNameEn || rec.rarestUnlock.achNameZh)) : '--';
    const rGame = rec.rarestUnlock ? (zh ? (rec.rarestUnlock.gameNameZh || rec.rarestUnlock.gameNameEn) : (rec.rarestUnlock.gameNameEn || rec.rarestUnlock.gameNameZh)) : '';
    ctx.fillText(truncate(rName, 16), 626, 502);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '13.5px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(truncate(rGame, 19), 626, 530);

    drawCard(882, 358, 262, 215);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(zh ? '⏱️ 年度最肝游戏' : '⏱️ Most Played Game', 904, 396);
    const tp = rec.topPlayedGames?.[0];
    ctx.fillStyle = '#f7c948';
    ctx.font = 'bold 34px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(tp ? formatPlaytime(tp.minutesPlayed, true) : '--', 904, 456);
    ctx.fillStyle = '#eaf3fc';
    ctx.font = 'bold 15px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    const tpName = tp ? (zh ? (tp.nameZh || tp.nameEn) : (tp.nameEn || tp.nameZh)) : '--';
    ctx.fillText(truncate(tpName, 16), 904, 502);
    ctx.fillStyle = '#8aa8c7';
    ctx.font = '13.5px "Segoe UI", "Microsoft YaHei UI", sans-serif';
    ctx.fillText(tp?.isCompleted100 ? (zh ? '★ 已达成 100% 全成就' : '★ 100% Perfect') : '', 904, 530);

    ctx.fillStyle = '#5a7896';
    ctx.font = '13.5px "Segoe UI", sans-serif';
    ctx.fillText(`Generated by Steam Achievement Hunter v${state.appVersion}`, 56, H - 52);
    ctx.textAlign = 'right';
    ctx.fillText('github.com/Mymumu/Steam-Achievement-Hunter', W - 56, H - 52);
    ctx.textAlign = 'left';

    try {
      const dataUrl = canvas.toDataURL('image/png');
      const res = await invokeHost('saveRecapImage', {
        fileName: `Steam_Year_${rec.year}_${gamerName.replace(/[^a-zA-Z0-9_-]/g, '')}.png`,
        dataUrl
      });
      showToast(zh ? `年度战绩图已保存：${res.fileName}` : `Saved recap PNG: ${res.fileName}`, 'success', 4000);
    } catch (err) {
      showToast(err.message, 'error', 4500);
    }
  }

  function switchSettingsTab(tab) {
    state.settingsTab = tab || 'general';
    document.querySelectorAll('#settingsTabs .modal-tab').forEach((btn) => {
      btn.classList.toggle('active', btn.getAttribute('data-settings-tab') === state.settingsTab);
    });
    $('settingsTabGeneral').classList.toggle('hidden', state.settingsTab !== 'general');
    $('settingsTabHelp').classList.toggle('hidden', state.settingsTab !== 'help');
    $('settingsTabAbout').classList.toggle('hidden', state.settingsTab !== 'about');
    if (state.settingsTab !== 'general') renderSettingsHelpAndAbout();
  }

  function renderSettingsHelpAndAbout() {
    const zh = isChineseUi();
    const helpEl = $('settingsTabHelp');
    const aboutEl = $('settingsTabAbout');
    if (!helpEl || !aboutEl) return;

    helpEl.innerHTML = zh ? `
      <div class="help-card">
        <h4>⚡ 免配置本机直读 & 云端全库同步</h4>
        <ul>
          <li>软件启动时会自动识别本机 Steam 客户端（<code>loginusers.vdf</code>、<code>localconfig.vdf</code> 与 <code>appcache/stats</code>），无需密码秒开已玩游戏与本地成就。</li>
          <li>在「常规设置」中扫码登录 Steam 或填入 <code>Steam Web API Key</code>，即可同步未在本机玩过的全部云端库存、私密资料成就与官方 <strong>资料受限（Profile Features Limited）</strong> 标识。</li>
        </ul>
      </div>
      <div class="help-card">
        <h4>🎯 进行中筛选 & 忽略列表 & 隐藏成就</h4>
        <ul>
          <li><strong>进行中</strong> 仅包含已解锁 ≥1 个成就但未达 100% 的游戏，自动排除云挂卡 0 成就游戏。</li>
          <li>右键任意游戏卡片（或在详情页顶部）可一键 <strong>忽略</strong>、<strong>启动</strong>、<strong>打开目录</strong> 或通过 Steam <strong>卸载</strong>。</li>
          <li>点开成就详情默认 <strong>English</strong>，切换「简体中文」或「中英双语」时优先显示官方中文，无官方中文则自动调用微软 Edge 批量翻译并缓存；每条成就旁直接提供「复制」与「🔎」Google 攻略搜索。</li>
        </ul>
      </div>
      <div class="help-card">
        <h4>🌍 扩展新语种（零代码贡献）</h4>
        <ul>
          <li>点击「常规设置 → 📂 语言包目录」，复制 <code>en.json</code> 并重命名为 <code>ja.json</code> / <code>ko.json</code> 等即可热加载新语言，也可直接向 GitHub 仓库提交 PR。</li>
        </ul>
      </div>
    ` : `
      <div class="help-card">
        <h4>⚡ Local Auto-Detect & Full Cloud Sync</h4>
        <ul>
          <li>Automatically reads your local Steam client (<code>loginusers.vdf</code>, <code>localconfig.vdf</code>, <code>appcache/stats</code>) with zero setup.</li>
          <li>Sign in via QR or add a <code>Steam Web API Key</code> in General Settings to sync unplayed cloud games, private profiles, and official <strong>Profile Features Limited</strong> status.</li>
        </ul>
      </div>
      <div class="help-card">
        <h4>🎯 In Progress, Ignore List & Bilingual Guides</h4>
        <ul>
          <li><strong>In Progress</strong> only counts games with ≥1 unlocked achievement below 100%, filtering out 0-achievement idled games.</li>
          <li>Right-click any game card to launch, open folder, ignore, or uninstall cleanly via Steam.</li>
          <li>Achievement details open in <strong>English</strong> by default; switching to Chinese or Bilingual automatically uses official Chinese or seamlessly translates and caches missing entries (Microsoft Edge primary + Google / MyMemory fallback), with inline Copy & 🔎 Google Guide buttons beside each rarity badge.</li>
        </ul>
      </div>
      <div class="help-card">
        <h4>🌍 Adding New UI Languages (Zero Code)</h4>
        <ul>
          <li>Open <strong>General → Locales Folder</strong> and drop a translated <code>.json</code> file (copied from <code>en.json</code>) to add a new language immediately, or submit a PR on GitHub.</li>
        </ul>
      </div>
    `;

    const logs = zh ? [
      {
        ver: 'v1.2.0',
        title: '全局 Pin 顶栏、自适应多列成就网格、Edge 极速自动翻译与智能未完成筛选',
        latest: true,
        items: [
          '详情页顶部操作栏精简：将「🔄 刷新」内联至游戏标题右侧（带旋转反馈），移除顶部较少使用的「标记曾全成就」按钮。',
          '游戏头卡右上角新增全局「📌 固定（Pin）」按钮：向下滚动长成就列表时顶部导航与游戏信息栏始终吸附，跨游戏全局持久化记忆。',
          '成就列表升级为自适应多列网格（窄屏 1 列、桌面 2 列、宽屏 3 列，支持一键切换多列/单列）；未 100% 游戏点开默认直达「🔒 未完成」筛选，已全成就游戏默认停留在「全部成就」。',
          '极简语言栏（English | 简体中文 | 中英双语）+ 切中文/双语无缝自动翻译 + 14px 极简旋转细圆环 Loading；免费翻译引擎升级为微软 Edge 官方批量首选 → Google GTX（6s 超时 + 熔断）→ MyMemory 兜底，自动补全旧缓存漏翻描述。',
          '成就卡片精简排版：紧贴全球解锁率右侧提供轻巧的「复制」与「🔎」（Google 搜索攻略）内联按钮；设置页「界面显示语言」新增通用 🌐 地球语言图标。'
        ]
      },
      {
        ver: 'v1.1.0',
        title: '统计年度总结、战绩长图导出、滚动记忆与断代代理自愈',
        latest: false,
        items: [
          '全新「🗓️ 历年年度总结（My Year on Steam）」：按年查看解锁成就、全成就荣誉封面墙、1~12 月分布、最肝月份、最长连击天数、年度最稀有成就与时长 Top 5，并支持一键「📸 导出年度战绩图 PNG」。',
          '统计面板升级：新增「🏆 全成就荣誉时间线 / 🕒 最近解锁」切换、「💎 最稀有 / ⏱️ 历史时长 Top 15」展柜切换与「⚡ 补齐未缓存明细」批量拉取按钮。',
          '新增智能本地代理自愈（ResilientHttpHandler）：关闭 Clash / v2rayN 残留系统代理时自动秒切直连，不再卡死报错。',
          '新增品牌动画启动页、HiDPI PerMonitorV2 清单与 WebView2 锁冲突自动回退，适配竖屏 / 窄副屏响应式布局。',
          '返回游戏库 / 本地库 / 统计面板自动恢复精确滚动位置并高亮「刚刚查看」游戏；详情页新增一键「📋 复制」游戏名；新增 DLC 预警条支持智能暂隐；设置弹窗升级 3 标签页（常规 / 帮助 / 关于）。'
        ]
      },
      {
        ver: 'v1.0.0',
        title: '首个公开开源版本发布',
        latest: false,
        items: [
          '支持本机 Steam 客户端免登录直读 + 扫码 / Web API Key 完整云端同步。',
          '支持进行中筛选（排除 0 成就挂卡游戏）、忽略列表、新增 DLC 成就预警、资料受限标识、大库存渐进式渲染、本地库一键启动/卸载、双主题与零代码可扩展多语言。'
        ]
      }
    ] : [
      {
        ver: 'v1.2.0',
        title: 'Global Sticky Pin, Multi-Column Grid, Edge Auto-Translator & Smart Locked Filter',
        latest: true,
        items: [
          'Moved Refresh right beside the game title with spin animation and removed the rarely used "Mark Previously 100%" button for a cleaner action bar.',
          'Added a global sticky "📌 Pin" button at the top-right of the game hero card (remembered across all games).',
          'Upgraded achievements to a responsive 1–3 column card grid with a grid/list toggle; incomplete games now open directly on "🔒 Locked" while 100% Perfect games open on "All".',
          'Streamlined language bar to English | 简体中文 | Bilingual with automatic background translation + minimal 14px loading ring; upgraded built-in free translator to Microsoft Edge JSON batch primary -> Google GTX (6s timeout + circuit breaker) -> MyMemory fallback with partial-cache backfill.',
          'Placed compact inline "Copy" and "🔎" (Google Guide Search) pills right beside each achievement rarity badge, and added a universal globe badge next to Interface Language in Settings.'
        ]
      },
      {
        ver: 'v1.1.0',
        title: 'Yearly Recaps, PNG Poster Export, Scroll Memory & Dead-Proxy Auto-Fallback',
        latest: false,
        items: [
          'Added "🗓️ My Year on Steam" Yearly Recaps per year: unlocked achievements, 100% trophy wall, 12-month mini chart, busiest month, longest streak, rarest unlock, Top 5 most played & one-click "📸 Export Recap PNG".',
          'Upgraded Stats dashboard with Perfect Completions / Recent Unlocks toggle, Rarest / Top 15 Most Played showcase & one-click "⚡ Cache Missing Details".',
          'Added ResilientHttpHandler smart dead-proxy auto-fallback when local Clash/v2rayN proxy exits.',
          'Added branded animated splash screen, PerMonitorV2 HiDPI manifest, WebView2 lock fallback & responsive portrait monitor layout.',
          'Preserves exact scroll position & highlights Last Viewed game on return, adds one-click Copy Game Title button, smart dismissible New DLC alert banner & 3-tab Settings modal (General / Help / About).'
        ]
      },
      {
        ver: 'v1.0.0',
        title: 'Initial Open-Source Release',
        latest: false,
        items: [
          'Zero-friction local Steam auto-detect + optional QR sign-in / Web API Key full cloud sync.',
          'In Progress filter, Ignore list, New DLC alerts, Profile-Limited detection, chunked large-library rendering, local launch/uninstall, Dark/Light themes & extensible i18n.'
        ]
      }
    ];

    aboutEl.innerHTML = `
      <div class="about-hero">
        <img class="about-hero-icon" src="app-icon.png" alt="" />
        <div class="about-hero-meta">
          <h4>${esc(t('app.title'))} <span class="version-pill">v${esc(state.appVersion)}</span></h4>
          <p>${zh ? '专为 Steam 成就猎人打造的轻量级开源桌面追踪工具（只读安全，不修改任何成就）' : 'Lightweight open-source Windows desktop tracker for Steam achievement hunters (100% read-only)'}</p>
          <div class="about-badges">
            <span class="about-badge">.NET 9 WPF</span>
            <span class="about-badge">WebView2</span>
            <span class="about-badge">MIT License</span>
            <button class="mini-btn" id="aboutOpenGithubBtn">🔗 GitHub</button>
          </div>
        </div>
      </div>
      <div class="changelog-heading">${zh ? '📋 更新日志' : '📋 Changelog'}</div>
      <div class="changelog-list">
        ${logs.map((log) => `
          <div class="changelog-item ${log.latest ? 'is-latest' : ''}">
            <div class="changelog-header">
              <div class="changelog-ver-group">
                <span class="changelog-ver">${esc(log.ver)}</span>
                <span class="changelog-title">${esc(log.title)}</span>
              </div>
              ${log.latest ? `<span class="changelog-latest-tag">${zh ? '当前版本' : 'Latest'}</span>` : ''}
            </div>
            <ul>${log.items.map((it) => `<li>${esc(it)}</li>`).join('')}</ul>
          </div>
        `).join('')}
      </div>
    `;

    const ghBtn = $('aboutOpenGithubBtn');
    if (ghBtn) {
      ghBtn.addEventListener('click', () => invokeHost('openUrl', { url: 'https://github.com/Mymumu/Steam-Achievement-Hunter' }));
    }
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
    if (state.activeGame) renderDetailHero();
  }

  function hasAsciiLetters(s) {
    if (!s) return false;
    const m = String(s).match(/[A-Za-z]/g);
    return !!(m && m.length >= 2);
  }

  function isUntranslatedText(en, zh) {
    const cleanEn = String(en || '').replace(/\s+/g, ' ').trim();
    if (!cleanEn || !hasAsciiLetters(cleanEn)) return false;
    const cleanZh = String(zh || '').replace(/\s+/g, ' ').trim();
    if (!cleanZh) return true;
    return cleanEn.toLowerCase() === cleanZh.toLowerCase();
  }

  function achievementNeedsZhTranslation(a) {
    if (!a || a.hasOfficialZh) return false;
    if (!a.isMachineTranslatedZh) return true;
    if (isUntranslatedText(a.descriptionEn, a.descriptionZh)) return true;
    if (!a.nameZh && hasAsciiLetters(a.nameEn)) return true;
    return false;
  }

  async function autoTranslateActiveGameIfNeeded() {
    if (!state.activeGame) return;
    if (state.achLang !== 'zh' && state.achLang !== 'both') return;
    const reqAppId = state.activeGame.appId;
    if (state.translatingAppId === reqAppId) return;
    const missingItems = state.activeAchievements.filter(achievementNeedsZhTranslation);
    if (missingItems.length === 0) return;
    if (state.autoTranslatedApps.has(reqAppId)) return;

    const badge = $('autoTranslatingBadge');
    state.translatingAppId = reqAppId;
    if (badge) badge.classList.remove('hidden');

    try {
      const res = await invokeHost('translateGameAchievements', { appId: reqAppId });
      if (!state.activeGame || state.activeGame.appId !== reqAppId) return;
      if (Array.isArray(res.achievements)) {
        state.activeAchievements = res.achievements;
        renderAchievementsList();
      }
      const stillMissing = state.activeAchievements.filter(achievementNeedsZhTranslation).length;
      if (stillMissing === 0) {
        state.autoTranslatedApps.add(reqAppId);
      }
      if ((res.translatedCount || 0) > 0) {
        showToast(t('toast.autoTranslated', { count: res.translatedCount }), 'success', 2600);
      } else if (stillMissing > 0) {
        showToast(t('toast.translateFail', { err: isChineseUi() ? '免费翻译接口暂不可用，可稍后重试或在设置中配置翻译引擎' : 'Free translator temporarily unavailable; retry later or configure an API in Settings' }), 'error', 4500);
      }
    } catch (err) {
      if (state.activeGame?.appId === reqAppId) {
        showToast(t('toast.translateFail', { err: err.message }), 'error', 4500);
      }
    } finally {
      if (state.translatingAppId === reqAppId) {
        state.translatingAppId = 0;
        if (badge) badge.classList.add('hidden');
      }
    }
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

      const rarityBadge = a.rarityPercentage > 0
        ? `<span class="ach-rarity-pill ${isRare ? 'is-rare' : ''}" title="${esc(t('ach.rarityTitle'))}">${isRare ? '💎' : '📊'} ${a.rarityPercentage.toFixed(1)}%</span>`
        : '';

      return `
        <article class="ach-card ${a.isUnlocked ? 'unlocked' : 'locked'}">
          <div class="ach-icon-wrap">
            ${iconHtml}
            ${a.isUnlocked ? '<span class="ach-check-dot">✓</span>' : ''}
          </div>
          <div class="ach-main">
            <div class="ach-header-row">
              <div class="ach-title-group">
                ${nameHtml}
                ${secretBadge}
                ${mtBadge}
              </div>
            </div>
            ${descHtml}
            <div class="ach-meta-row">
              <div class="ach-meta-left">
                ${unlockTime}
                ${rarityBadge}
                <button class="ach-inline-btn" data-copy-en="${esc(a.nameEn)}" title="${esc(t('ach.copyEnTitle'))}">${esc(t('ach.copyShort'))}</button>
                <button class="ach-inline-btn ach-inline-icon" data-guide-google="${esc(a.nameEn)}" title="${esc(t('ach.guideGoogleTitle'))}">🔎</button>
              </div>
            </div>
          </div>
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
    $('hydrateMissingStatsBtn').addEventListener('click', async () => {
      const btn = $('hydrateMissingStatsBtn');
      btn.disabled = true;
      btn.textContent = isChineseUi() ? '⏳ 正在补齐明细...' : '⏳ Caching details...';
      try {
        const res = await invokeHost('hydrateMissingStatsGames');
        if (res?.stats) {
          state.statsData = res.stats;
          renderStatsView(res.stats);
        }
        showToast(t('toast.hydrated', { count: res?.hydratedCount || 0 }), 'success');
      } catch (err) {
        showToast(err.message, 'error');
      } finally {
        btn.disabled = false;
        if (state.statsData) renderStatsView(state.statsData);
      }
    });
    $('statsLeftToggle').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      state.statsLeftTab = btn.getAttribute('data-left-tab') || 'perfect';
      renderStatsLeftPanel(state.statsData);
    });
    $('statsShowcaseToggle').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      state.statsShowcaseTab = btn.getAttribute('data-showcase') || 'rarest';
      renderStatsRightPanel(state.statsData);
    });
    $('yearlyPills').addEventListener('click', (e) => {
      const btn = e.target.closest('[data-recap-year]');
      if (!btn) return;
      state.selectedRecapYear = Number(btn.getAttribute('data-recap-year'));
      renderYearlyRecapSection(state.statsData);
    });
    $('exportYearPngBtn').addEventListener('click', () => exportYearlyRecapPng());
    $('yearlyRecapBody').addEventListener('click', (e) => {
      const toggleBtn = e.target.closest('[data-toggle-wall-year]');
      if (toggleBtn) {
        const yr = Number(toggleBtn.getAttribute('data-toggle-wall-year'));
        if (state.expandedRecapWallYears.has(yr)) state.expandedRecapWallYears.delete(yr);
        else state.expandedRecapWallYears.add(yr);
        renderYearlyRecapSection(state.statsData);
        return;
      }
      const openEl = e.target.closest('[data-stats-open]');
      if (openEl) openGameDetail(Number(openEl.getAttribute('data-stats-open')), false);
    });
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

    $('statsView').addEventListener('click', (e) => {
      const btn = e.target.closest('[data-collapse-stats]');
      if (!btn) return;
      const key = btn.getAttribute('data-collapse-stats');
      if (!key) return;
      state.statsCollapsed[key] = !state.statsCollapsed[key];
      try { localStorage.setItem('sah_stats_collapsed', JSON.stringify(state.statsCollapsed)); } catch {}
      applyStatsCollapsedUi();
    });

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

    function setLoginProgressVisible(visible, detailText = '') {
      const box = $('loginProgressBox');
      const detail = $('loginProgressDetail');
      if (box) box.classList.toggle('hidden', !visible);
      if (detail) detail.textContent = detailText || '';
    }

    async function startSteamWebLogin(triggerBtn) {
      const errBox = $('loginErrorBox');
      if (errBox) errBox.classList.add('hidden');
      if (triggerBtn) triggerBtn.disabled = true;
      setLoginProgressVisible(true, t('login.cachingWaiting'));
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
        setLoginProgressVisible(false);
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
      setLoginProgressVisible(true, t('login.cachingWaiting'));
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
        setLoginProgressVisible(false);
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

    $('dismissLostBannerBtn').addEventListener('click', () => {
      const sig = $('lostCompletionBanner').dataset.lostSig || '';
      if (sig) {
        state.dismissedLostSignature = sig;
        localStorage.setItem('sah_dismissed_lost_sig', sig);
      }
      $('lostCompletionBanner').classList.add('hidden');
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
        openGameDetail(
          Number(card.getAttribute('data-open-game')),
          false,
          null,
          card.getAttribute('data-open-from') === 'recent'
        );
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
    $('backToLibraryBtn').addEventListener('click', () => returnFromDetailView());

    $('copyDetailTitleBtn').addEventListener('click', async () => {
      const text = $('detailTitlePrimary')?.textContent?.trim() || '';
      if (!text || text === '--') return;
      try {
        await navigator.clipboard.writeText(text);
        showToast(t('toast.copied', { text }), 'success', 1800);
      } catch {
        showToast(t('toast.copyFail'), 'error');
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

    $('detailPinBtn')?.addEventListener('click', () => {
      state.detailHeaderPinned = !state.detailHeaderPinned;
      try { localStorage.setItem('sah_detail_header_pinned', state.detailHeaderPinned ? '1' : '0'); } catch {}
      applyDetailPinUi();
      showToast(state.detailHeaderPinned ? t('toast.pinEnabled') : t('toast.pinDisabled'), 'info', 2200);
    });

    $('achLayoutSwitch')?.addEventListener('click', (e) => {
      const btn = e.target.closest('[data-ach-layout]');
      if (!btn) return;
      state.achLayout = btn.getAttribute('data-ach-layout') === 'list' ? 'list' : 'grid';
      try { localStorage.setItem('sah_ach_layout', state.achLayout); } catch {}
      applyAchLayoutUi();
    });

    window.addEventListener('resize', () => {
      if (state.detailHeaderPinned) syncTopbarHeightVar();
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

    // Language Segment (EN default; auto-translate missing Chinese on ZH / Bilingual)
    $('langSegment').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      state.achLang = btn.getAttribute('data-lang') || 'en';
      updateLangButtonsUi();
      renderAchievementsList();
      if (state.achLang === 'zh' || state.achLang === 'both') {
        autoTranslateActiveGameIfNeeded();
      }
    });

    $('achFilterPills').addEventListener('click', (e) => {
      const btn = e.target.closest('.pill');
      if (!btn) return;
      state.achFilterUserTouched = true;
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

      const gBtn = e.target.closest('[data-guide-google]');
      if (gBtn && state.activeGame) {
        const achName = gBtn.getAttribute('data-guide-google') || '';
        const gameName = state.activeGame.nameEn || state.activeGame.nameZh || '';
        const q = encodeURIComponent(`"${gameName}" "${achName}" steam achievement guide`);
        invokeHost('openUrl', { url: `https://www.google.com/search?q=${q}` });
      }
    });

    // Settings Modal
    $('settingsBtn').addEventListener('click', () => {
      switchSettingsTab('general');
      $('settingsModal').classList.remove('hidden');
      loadTranslatorSettings();
    });
    $('settingsTabs').addEventListener('click', (e) => {
      const btn = e.target.closest('.modal-tab');
      if (!btn) return;
      switchSettingsTab(btn.getAttribute('data-settings-tab') || 'general');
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
          returnFromDetailView();
        }
      }
    });
  }

  applyTheme(state.theme, false);
  bindEvents();
  bootstrap();
})();
