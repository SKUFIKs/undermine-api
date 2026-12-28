const API_BASE = '/api/v1.0';
let token = localStorage.getItem('admin_token') || null;
let currentPage = 'dashboard';
let buildsPage = 1;
const buildsPageSize = 20;
let buildsTotalPages = 0;
let buildsStatus = '';
let buildsTimer = null;
let buildLogTimer = null;
let searchTimer = null;
let userQuery = '';
let serverBuilds = []; // completed builds offered by the server-modal build picker

// Activity log filtering/paging state.
let activityPage = 1;
let activityTotalPages = 0;
const activityPageSize = 25;
let activityQuery = '';
let activityAction = '';
let activityActor = '';
let activityDays = 0;
let activitySearchTimer = null;
let evidenceObjectUrl = null;

// Crash reports filtering/paging state
let reportsPage = 1;
let reportsTotalPages = 0;
const reportsPageSize = 20;
let reportsStatus = '';
let reportsKind = '';
let reportsQuery = '';
let reportsSearchTimer = null;

// Applications / Access Gate state
let applicationsTab = 'campaigns';
let applicationCampaigns = [];
let applicationsPage = 1;
let applicationsTotalPages = 0;
const applicationsPageSize = 20;
let applicationsQuery = '';
let applicationsCampaignId = '';
let applicationsStatus = '';
let applicationsSearchTimer = null;
let currentQuestionsCampaign = null;
let currentQuestions = [];
let editingQuestionId = null;
let questionsModalNotice = null;
let applicationAnnouncementChats = [];
let questionOptionDraft = [];
let campaignModalIsNew = false;
let campaignSlugTouched = false;
let applicationEditor = null;
let accessGrantsPage = 1;
let accessGrantsTotalPages = 0;
const accessGrantsPageSize = 20;
let accessGrantsQuery = '';
let accessGrantsStatus = '';
let accessGrantsSource = '';
let accessGrantsSearchTimer = null;
let accessGrantsCache = new Map();
let accessGateCurrentSettings = {};
let captchaSettings = {};

// Information announcements state.
let informationAnnouncements = [];
let announcementKnownChats = [];
let announcementEditor = null;

// In-game chat filtering/live refresh state.
let chatPage = 1;
let chatTotalPages = 0;
const chatPageSize = 50;
let chatQuery = '';
let chatServerId = '';
let chatLive = true;
let chatTimer = null;
let chatSearchTimer = null;
let chatServersLoaded = false;

// Player statistics filtering/paging state.
let playerStatsPage = 1;
let playerStatsTotalPages = 0;
const playerStatsPageSize = 50;
let playerStatsQuery = '';
let playerStatsServerId = '';
let playerStatsSearchTimer = null;
let playerStatsServersLoaded = false;

// Effective access of the signed-in account, loaded from /admin/me. The admin role always
// has every permission; moderator/user permissions are configured in Settings.
let myPermissions = new Set();
let myRole = '';
let isAdmin = false;
// Display time zone configured in the API (global_settings["TimeZone"]). All dates in the
// panel are formatted in this zone rather than the browser's local zone so every admin sees
// the same wall-clock time as the Telegram bot and the API messages.
let currentTimeZone = 'Asia/Yekaterinburg';

function can(permission) {
    return isAdmin || myPermissions.has(permission);
}

function roleRank(role) {
    switch (String(role || '').toLowerCase()) {
        case 'admin': return 3;
        case 'moderator': return 2;
        case 'user': return 1;
        default: return 0;
    }
}

function canManageRole(role) {
    return isAdmin || roleRank(role) <= roleRank(myRole);
}

// Build editor state (modal). The file list is loaded once per build and kept in memory;
// editing a file updates both the list entry and the stored manifest through the API.
let editorBuild = null;
let editorFiles = [];
let editorDirectories = [];
let editorBreadcrumbs = [];
let editorCurrentPath = '';
let editorSelectedPath = null;
let editorFileContent = null;
let editorDirty = false;
let editorTab = 'files';
let editorPresets = [];
let editorSearch = '';

// ---------- helpers ----------

function esc(value) {
    if (value === null || value === undefined) return '';
    return String(value)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

function roleStatusClass(role) {
    const value = String(role || '').toLowerCase();
    if (value === 'admin') return 'status-role-admin';
    if (value === 'moderator') return 'status-role-moderator';
    return 'status-role-user';
}

const ACTIVITY_ACTION_LABELS = {
    create_server: 'Create server',
    update_server: 'Update server',
    delete_server: 'Delete server',
    create_build: 'Create build',
    delete_build: 'Delete build',
    import_modpack: 'Import modpack',
    create_preset: 'Create preset',
    update_preset: 'Update preset',
    delete_preset: 'Delete preset',
    add_preset_mod: 'Add preset mod',
    add_preset_custom_file: 'Add preset file',
    delete_preset_mod: 'Delete preset mod',
    toggle_preset_mod: 'Toggle preset mod',
    ban_user: 'Ban user',
    unban_user: 'Unban user',
    change_role: 'Change role',
    change_password: 'Change password',
    change_own_password: 'Change own password',
    delete_user: 'Delete user',
    update_role_permissions: 'Update role permissions',
    update_telegram_command_access: 'Update bot command access',
    set_maintenance: 'Set maintenance mode',
    create_build_directory: 'Create build folder',
    delete_build_directory: 'Delete build folder',
    update_build_settings: 'Update build settings',
    update_report: 'Update crash report',
    update_client_report: 'Update crash report',
    delete_client_report: 'Delete crash report',
    delete_build_file: 'Delete build file',
    rename_build_file: 'Rename build file',
    update_build_file_policy: 'Update build file policy',
    upload_build_file: 'Upload build file',
    create_build_file: 'Create build file',
    set_client_downloads: 'Set client downloads',
    update_download_artifact: 'Update download artifact',
    build_clean_archive: 'Build clean archive',
    register_server_auth_key: 'Register server auth key',
    revoke_server_auth_key: 'Revoke server auth key',
    create_application_campaign: 'Recruitment created',
    update_application_campaign: 'Recruitment updated',
    delete_application_campaign: 'Recruitment deleted',
    clone_application_campaign: 'Recruitment cloned',
    set_application_campaign_status: 'Recruitment status changed',
    create_application_question: 'Question created',
    update_application_question: 'Question updated',
    delete_application_question: 'Question deleted',
    deactivate_application_question: 'Question hidden',
    restore_application_question: 'Question restored',
    reorder_application_questions: 'Question order changed',
    announce_application_campaign: 'Recruitment announcement queued',
    announce_application_campaign_on_open: 'Recruitment opening announcement',
    create_information_announcement: 'Information announcement created',
    update_information_announcement: 'Information announcement updated',
    delete_information_announcement: 'Information announcement deleted',
    send_information_announcement: 'Information announcement sent',
    update_announcement_chat: 'Announcement chat updated',
    delete_announcement_chat: 'Announcement chat removed',
    submit_application: 'Application submitted',
    submit_survey_response: 'Survey response submitted',
    review_application: 'Application moved to review',
    withdraw_application: 'Application withdrawn',
    update_application_note: 'Application note updated',
    approve_application: 'Application approved',
    reject_application: 'Application rejected',
    update_access_gate_settings: 'Update Access Gate',
    create_access_grant: 'Create access grant',
    update_access_grant: 'Update access grant',
    revoke_access_grant: 'Revoke access grant'
};

function activityActionLabel(action) {
    const key = String(action || '').toLowerCase();
    if (ACTIVITY_ACTION_LABELS[key]) return ACTIVITY_ACTION_LABELS[key];
    return key
        .split('_')
        .filter(Boolean)
        .map(word => word[0].toUpperCase() + word.slice(1))
        .join(' ') || action;
}

function activityActionClass(action) {
    const key = String(action || '').toLowerCase();
    if (/^(delete|ban|change_password)/.test(key)) return 'activity-action-danger';
    if (/^(update|change|set_|rename|toggle_)/.test(key)) return 'activity-action-warn';
    if (/^(create|add_|import|upload)/.test(key)) return 'activity-action-create';
    return '';
}

function truncateText(value, max) {
    const text = String(value || '');
    return text.length > max ? text.slice(0, max - 1) + '…' : text;
}

function val(id) {
    const el = document.getElementById(id);
    return el ? String(el.value || '').trim() : '';
}

function tzDate(value) {
    if (value === null || value === undefined || value === '') return null;
    let d;
    if (value instanceof Date) {
        d = value;
    } else if (typeof value === 'number') {
        d = new Date(value);
    } else {
        d = new Date(String(value).replace(/(\.\d{3})\d+/, '$1'));
    }
    return isNaN(d.getTime()) ? null : d;
}

function fmtInZone(date, options) {
    if (!date || isNaN(date.getTime())) return '';
    const opts = options || {};
    if (currentTimeZone) {
        try {
            return new Intl.DateTimeFormat('ru-RU', { ...opts, timeZone: currentTimeZone })
                .format(date)
                .replace(',', '');
        } catch {
            // Invalid/unsupported zone: fall back to the browser zone below.
        }
    }
    return new Intl.DateTimeFormat('ru-RU', opts).format(date).replace(',', '');
}

function fmtDateTime(date, withSeconds) {
    const options = {
        year: 'numeric',
        month: '2-digit',
        day: '2-digit',
        hour: '2-digit',
        minute: '2-digit',
        hourCycle: 'h23'
    };
    if (withSeconds) options.second = '2-digit';
    return fmtInZone(date, options);
}

function fmtDate(unixSeconds) {
    if (!unixSeconds) return 'Never';
    const d = tzDate(Number(unixSeconds) * 1000);
    return d ? fmtDateTime(d) : 'Never';
}

function fmtMillis(value) {
    if (!value) return '-';
    const d = tzDate(Number(value));
    return d ? fmtDateTime(d, true) : '-';
}

function fmtBanExpiry(unixSeconds) {
    if (!unixSeconds) return 'permanent';
    return 'until ' + fmtDate(unixSeconds);
}

function fmtPlayTime(seconds) {
    const total = Math.max(0, Math.floor(Number(seconds) || 0));
    const hours = Math.floor(total / 3600);
    const minutes = Math.floor((total % 3600) / 60);
    if (hours > 0) return `${hours}h ${minutes}m`;
    if (minutes > 0) return `${minutes}m`;
    return `${total}s`;
}

// Build failure messages are prefixed with an attempt counter ("2|error text").
function cleanError(message) {
    if (!message) return '';
    const parts = String(message).split('|');
    return parts.length > 1 ? parts.slice(1).join('|') : message;
}

// ---------- byte / size / log-time formatting ----------

function fmtBytes(bytes) {
    if (bytes === null || bytes === undefined) return '—';
    if (bytes >= 1073741824) return (bytes / 1073741824).toFixed(2) + ' GB';
    if (bytes >= 1048576) return (bytes / 1048576).toFixed(1) + ' MB';
    if (bytes >= 1024) return (bytes / 1024).toFixed(1) + ' KB';
    return bytes + ' B';
}

function fmtSpeed(bytesPerSecond) {
    if (!bytesPerSecond || bytesPerSecond <= 0) return '';
    return fmtBytes(bytesPerSecond) + '/s';
}

// ISO timestamps from System.Text.Json include 7 fractional digits; JS Date handles 3,
// so normalize before parsing to stay safe across browsers.
function fmtLogTime(value) {
    if (!value) return '';
    const d = tzDate(String(value));
    return d ? fmtDateTime(d, true) : '';
}

function fmtTimestamp(value) {
    if (!value) return '—';
    const d = tzDate(String(value));
    return d ? fmtDateTime(d, true) : '—';
}

// ---------- toast notifications ----------
//
// The admin panel never uses blocking toast('error', ): errors and confirmations slide in from
// the top of the screen (same pattern as the launcher's toast) and disappear on their own.

const TOAST_ICONS = {
    error: '<svg class="toast-ico" viewBox="0 0 24 24"><circle cx="12" cy="12" r="10"/><line x1="12" y1="8" x2="12" y2="12.5"/><line x1="12" y1="16" x2="12.01" y2="16"/></svg>',
    success: '<svg class="toast-ico" viewBox="0 0 24 24"><path d="M22 11.08V12a10 10 0 1 1-5.93-9.14"/><polyline points="22 4 12 14.01 9 11.27"/></svg>',
    info: '<svg class="toast-ico" viewBox="0 0 24 24"><circle cx="12" cy="12" r="10"/><line x1="12" y1="16" x2="12" y2="12"/><line x1="12" y1="8" x2="12.01" y2="8"/></svg>'
};

function toast(type, message) {
    if (!message) return;
    const host = document.getElementById('toasts');
    if (!host) return;

    const kind = TOAST_ICONS[type] ? type : 'info';
    const el = document.createElement('div');
    el.className = 'toast toast-' + kind;
    el.innerHTML = TOAST_ICONS[kind] + '<span class="toast-msg"></span>' +
        '<button class="toast-x" aria-label="Dismiss">&times;</button>';
    el.querySelector('.toast-msg').textContent = String(message);
    host.appendChild(el);

    let done = false;
    const remove = () => {
        if (done) return;
        done = true;
        clearTimeout(timer);
        el.classList.add('toast-out');
        setTimeout(() => el.remove(), 260);
    };
    const timer = setTimeout(remove, kind === 'error' ? 7000 : 4000);
    el.querySelector('.toast-x').addEventListener('click', remove);

    // Never let notifications pile up.
    while (host.children.length > 4) host.firstElementChild.remove();
}

// The API answers with machine-readable codes (BUILD_NOT_FOUND, ...) which mean nothing
// to an admin at 2 a.m. Known codes are translated; anything else is passed through.
const API_ERROR_TEXT = {
    'BUILD_NOT_FOUND': 'Build not found — it may have been deleted.',
    'MODPACK_NOT_FOUND': 'Modrinth project or version not found. Check the slug / version ID.',
    'SERVER_ALREADY_EXISTS': 'A server with this name already exists.',
    'BUILD_IN_PROGRESS': 'The build is being processed right now. Wait for it to finish.',
    'BUILD_NOT_EDITABLE': 'Files can only be edited after the build has completed.',
    'BUILD_FILE_NOT_FOUND': 'File not found in this build.',
    'MANIFEST_NOT_READY': 'The build has no client manifest yet.',
    'INVALID_PATH': 'Invalid file path.',
    'FILE_TOO_LARGE': 'The file is too large for this action.',
    'FILE_ALREADY_EXISTS': 'A file with that path already exists.',
    'NOT_TEXT_FILE': 'This file type cannot be edited as text. Upload a replacement instead.',
    'PRESET_MISMATCH': 'The preset does not match this build\'s Minecraft version or loader.',
    'INVALID_FILE_TYPE': 'Only .mrpack or .zip (CurseForge) files are accepted.',
    'VALIDATION_ERROR': 'Validation failed — check the form fields.',
    'UNAUTHORIZED': 'Your session is not valid. Please sign in again.',
    'FORBIDDEN': 'You do not have permission to perform this action.',
    'NOT_FOUND': 'The requested record was not found.',
    'RATE_LIMITED': 'Too many requests — wait a few seconds and try again.',
    'MAINTENANCE': 'The API is in maintenance mode.',
    'INVALID_URL': 'URL must be an absolute https:// address without credentials.',
    'INVALID_MESSAGE': 'The disabled-screen message must be at most 500 characters.',
    'INVALID_PLATFORM': 'Unknown download platform.',
    'INVALID_VARIANT': 'Unknown artifact variant for this platform.',
    'ARTIFACT_NOT_FOUND': 'Download artifact not found.',
    'FILE_REQUIRED': 'Choose a non-empty file to upload.',
    'GITHUB_RELEASE_NOT_FOUND': 'No matching launcher release was found (the repository may be private).',
    'GITHUB_RATE_LIMITED': 'GitHub API rate limit exceeded. Try again later.',
    'GITHUB_TIMEOUT': 'GitHub API request timed out. Try again later.',
    'GITHUB_UNAVAILABLE': 'Could not reach GitHub Releases.',
    'GITHUB_INVALID_RESPONSE': 'GitHub Releases returned an unexpected response.',
    'INVALID_TIME_ZONE': 'Unknown time zone. Use an IANA id such as Asia/Yekaterinburg.'
};

function friendlyError(message) {
    if (!message) return message;
    const key = String(message).trim().toUpperCase();
    return API_ERROR_TEXT[key] || message;
}

// ---------- auth ----------

async function login(username, password) {
    let res;
    try {
        res = await fetch(`${API_BASE}/login`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ login: username, password: password })
        });
    } catch (e) {
        throw new Error('Network error: the API is not responding. Check that the server is running.');
    }
    if (!res.ok) {
        const err = await res.json().catch(() => ({}));
        throw new Error(err.message || 'Invalid username or password');
    }
    const data = await res.json();
    if (!data.token) throw new Error('No token returned by the API');
    token = data.token;
    localStorage.setItem('admin_token', token);
}

function logout() {
    token = null;
    localStorage.removeItem('admin_token');
    stopBuildsRefresh();
    stopChatRefresh();
    showScreen('login');
}

// ---------- api helper ----------

async function api(path, options = {}) {
    // For FormData bodies the browser must set Content-Type itself (with the
    // multipart boundary); forcing application/json makes ASP.NET reject the
    // request with 415 Unsupported Media Type before it reaches the controller.
    const isFormData = typeof FormData !== 'undefined' && options.body instanceof FormData;
    let res;
    try {
        res = await fetch(`${API_BASE}${path}`, {
            ...options,
            headers: {
                ...(isFormData ? {} : { 'Content-Type': 'application/json' }),
                'Authorization': `Bearer ${token}`,
                ...(options.headers || {})
            }
        });
    } catch (e) {
        // fetch only rejects on network-level failures (API down, DNS, CORS).
        throw new Error('Network error: the API is not responding. Check that the server is running.');
    }

    if (res.status === 401) {
        logout();
        throw new Error('Session expired, please sign in again');
    }

    const text = await res.text();
    let body = null;
    if (text) {
        try { body = JSON.parse(text); } catch (e) { body = text; }
    }

    if (!res.ok) {
        const message = body && typeof body === 'object'
            ? (body.Message || body.message || body.Error || body.error)
            : body;
        throw new Error(friendlyError(message || `HTTP ${res.status}`));
    }

    return body;
}

// Binary variant of api() for evidence previews/downloads.
async function apiBlob(path) {
    let res;
    try {
        res = await fetch(`${API_BASE}${path}`, {
            headers: { 'Authorization': `Bearer ${token}` }
        });
    } catch (e) {
        throw new Error('Network error: the API is not responding. Check that the server is running.');
    }

    if (res.status === 401) {
        logout();
        throw new Error('Session expired, please sign in again');
    }

    if (!res.ok) {
        const text = await res.text();
        let message = `HTTP ${res.status}`;
        if (text) {
            try {
                const body = JSON.parse(text);
                message = body.message || body.Message || body.error || body.Error || message;
            } catch {
                message = text;
            }
        }
        throw new Error(friendlyError(message));
    }

    return res.blob();
}

// ---------- navigation ----------

function selectPage(page) {
    document.querySelectorAll('.sidebar a').forEach(l =>
        l.classList.toggle('active', l.dataset.page === page));
    document.querySelectorAll('.page').forEach(p =>
        p.classList.toggle('active', p.id === `page-${page}`));
}

document.querySelectorAll('.sidebar a').forEach(link => {
    link.addEventListener('click', (e) => {
        e.preventDefault();
        const page = link.dataset.page;
        selectPage(page);
        loadPage(page);
    });
});

function pageAllowed(page) {
    switch (page) {
        case 'dashboard': return true;
        case 'servers': return can('servers.view') || can('servers.create') || can('servers.edit');
        case 'chat': return can('servers.view');
        case 'player-stats': return can('servers.view');
        case 'builds': return can('builds.upload');
        case 'downloads': return can('builds.upload');
        case 'clean-builds': return can('clean_builds.issue');
        case 'presets': return can('presets.create');
        case 'users': return can('users.view');
        case 'reports': return can('reports.view');
        case 'applications': return can('applications.view');
        case 'announcements': return can('announcements.view');
        case 'activity': return can('activity.view');
        case 'settings': return isAdmin;
        default: return false;
    }
}

async function loadAccess() {
    const data = await api('/admin/me');
    isAdmin = !!data.isAdmin;
    myRole = String(data.role || '').toLowerCase();
    myPermissions = new Set(data.permissions || []);
    applyAccess();
    return data;
}

function applyAccess() {
    document.querySelectorAll('.sidebar a[data-page]').forEach(link => {
        link.parentElement.style.display = pageAllowed(link.dataset.page) ? '' : 'none';
    });

    const toggle = (id, allowed) => {
        const el = document.getElementById(id);
        if (el) el.style.display = allowed ? '' : 'none';
    };

    toggle('add-server-btn', can('servers.create'));
    toggle('add-build-btn', can('builds.upload'));
    toggle('import-modpack-btn', can('builds.upload'));
    toggle('repack-all-builds-btn', can('builds.upload'));
    toggle('downloads-sync-btn', can('builds.upload'));
    toggle('downloads-add-btn', can('builds.upload'));
    toggle('downloads-settings-group', isAdmin);
    toggle('downloads-clean-builds-section', can('clean_builds.issue'));
    toggle('add-preset-btn', can('presets.create'));
    toggle('add-application-campaign-btn', can('applications.manage'));
    toggle('add-application-survey-btn', can('applications.manage'));
    toggle('add-access-grant-btn', can('applications.manage'));
    toggle('add-announcement-btn', can('announcements.manage'));
    toggle('access-gate-save-btn', isAdmin);

    if (!pageAllowed(currentPage)) {
        selectPage('dashboard');
        currentPage = 'dashboard';
    }
}

async function loadPage(page) {
    if (!pageAllowed(page)) {
        selectPage('dashboard');
        page = 'dashboard';
    }

    if (page !== 'builds') stopBuildsRefresh();
    if (page !== 'chat') stopChatRefresh();
    currentPage = page;
    switch (page) {
        case 'dashboard': await loadDashboard(); break;
        case 'servers': await loadServers(); break;
        case 'chat':
            await loadChatServers(true);
            if (currentPage === 'chat') {
                await loadChat();
                startChatRefresh();
            }
            break;
        case 'player-stats':
            await loadPlayerStatsServers(true);
            if (currentPage === 'player-stats') {
                await loadPlayerStats();
            }
            break;
        case 'builds': await loadBuilds(); startBuildsRefresh(); break;
        case 'downloads':
            await loadDownloads();
            if (can('clean_builds.issue')) await loadCleanBuilds();
            break;
        case 'clean-builds': await loadCleanBuilds(); break;
        case 'presets': await loadPresets(); break;
        case 'users': await loadUsers(); break;
        case 'reports': await loadReports(); break;
        case 'applications': await loadApplications(); break;
        case 'announcements': await loadAnnouncements(); break;
        case 'activity': await loadActivity(); break;
        case 'settings': await loadSettings(); break;
    }
}

// ---------- dashboard ----------

async function loadDashboard() {
    const [users, servers, builds, maintenance] = await Promise.allSettled([
        can('users.view')
            ? api('/admin/users?page=1&pageSize=1')
            : Promise.reject(new Error('forbidden')),
        can('servers.view')
            ? api('/admin/servers')
            : Promise.reject(new Error('forbidden')),
        can('builds.upload')
            ? api('/builds?page=1&pageSize=1')
            : Promise.reject(new Error('forbidden')),
        isAdmin
            ? api('/admin/status/maintenance')
            : Promise.reject(new Error('forbidden'))
    ]);

    document.getElementById('stat-users').textContent =
        users.status === 'fulfilled' ? (users.value.totalCount || 0) : '—';
    document.getElementById('stat-servers').textContent =
        servers.status === 'fulfilled'
            ? (servers.value || []).filter(s => s.isActive).length
            : '—';
    document.getElementById('stat-builds').textContent =
        builds.status === 'fulfilled' ? ((builds.value && builds.value.totalCount) || 0) : '—';

    const mt = document.getElementById('stat-maintenance');
    if (maintenance.status === 'fulfilled') {
        mt.textContent = maintenance.value.isMaintenance ? 'ON' : 'OFF';
        mt.className = maintenance.value.isMaintenance ? 'is-on' : 'is-off';
    } else {
        mt.textContent = '—';
        mt.className = '';
    }
}

// ---------- servers ----------

function shortBuildId(id) {
    return id ? String(id).substring(0, 8) + '…' : '—';
}

function buildBadge(buildId) {
    if (buildId === null || buildId === undefined) {
        return '<span class="badge badge-off" title="Auto: newest completed build with matching versions is served">auto</span>';
    }
    if (buildId === '') return '<span class="badge badge-off" title="No manifest attached">none</span>';
    return `<span class="badge badge-on" title="Pinned build: ${esc(buildId)}">${esc(String(buildId).substring(0, 8))}…</span>`;
}

// Completed builds whose MC / loader / loader-build match the versions currently picked in the form.
function matchingCompletedBuilds() {
    const mc = val('server-version').toLowerCase();
    const loader = val('server-loader').toLowerCase();
    const lv = val('server-loader-version').trim();
    return (serverBuilds || []).filter(b =>
        b.status === 'completed' &&
        String(b.mcVersion || '').trim().toLowerCase() === mc &&
        String(b.loaderType || '').trim().toLowerCase() === loader &&
        String(b.loaderVersion || '').trim() === lv
    );
}

// Rebuilds the "Client Build" dropdown of the server modal, keeping `chosen` selected
// when possible. Values: __auto__ (follow matching builds), __none__ (no manifest),
// or a concrete build id.
function renderServerBuildPicker(chosen) {
    const el = document.getElementById('server-build');
    if (!el) return;
    const builds = serverBuilds || [];

    let target = (chosen === '' || chosen === '__none__') ? '__none__'
        : (chosen === null || chosen === undefined || chosen === '__auto__' || chosen === false) ? '__auto__'
        : String(chosen);

    const matches = matchingCompletedBuilds();
    const match = matches[0];
    const autoLabel = match
        ? `Auto — ${shortBuildId(match.buildId)} (${match.name})`
        : (val('server-version') ? 'Auto — no matching build yet' : 'Auto — choose versions first');

    const opts = [
        `<option value="__auto__">${esc(autoLabel)}</option>`,
        '<option value="__none__">— no manifest —</option>'
    ];

    let found = target === '__auto__' || target === '__none__';
    for (const b of builds) {
        if (b.status !== 'completed') continue;
        found = found || String(b.buildId) === target;
        const label = `${b.name} · MC ${b.mcVersion} · ${b.loaderType}${b.loaderVersion ? ' ' + b.loaderVersion : ''} · ${shortBuildId(b.buildId)}`;
        opts.push(`<option value="${esc(b.buildId)}">${esc(label)}</option>`);
    }
    // The pinned build may have been deleted; keep it visible so Save behaves predictably.
    if (target !== '__auto__' && target !== '__none__' && !found) {
        opts.push(`<option value="${esc(target)}">${esc(shortBuildId(target))} (build was deleted)</option>`);
    }

    el.innerHTML = opts.join('');
    el.value = target;
}

async function loadServers() {
    try {
        // /admin/servers returns every server (including inactive),
        // unlike the public /servers endpoint which only serves active servers.
        const servers = await api('/admin/servers');
        const tbody = document.querySelector('#servers-table tbody');

        if (!servers || !servers.length) {
            tbody.innerHTML = '<tr><td colspan="9">No servers yet. Use "Add Server" to create one.</td></tr>';
            return;
        }

        tbody.innerHTML = servers.map(s => `
            <tr>
                <td>${s.id}</td>
                <td>${esc(s.serverName)}</td>
                <td>${esc(s.appVersion)}</td>
                <td>${esc(s.loaderType)}</td>
                <td>${buildBadge(s.buildId)}</td>
                <td>${esc(s.ipAddress)}</td>
                <td><span class="status ${s.isActive ? 'status-active' : 'status-inactive'}">${s.isActive ? 'Active' : 'Inactive'}</span></td>
                <td>${serverPingBadge(s.status, s.averageOnline24h)}</td>
                <td>${serverActions(s)}</td>
            </tr>
        `).join('');
    } catch (e) {
        console.error(e);
        toast('error', 'Failed to load servers: ' + e.message);
    }
}

function serverPingBadge(status, averageOnline24h) {
    if (!status || !status.lastCheckedAt) {
        return '<span class="status status-inactive">Unknown</span>';
    }

    if (!status.isOnline) {
        const reason = status.lastError ? ` title="${esc(status.lastError)}"` : '';
        const avg = averageOnline24h != null ? `avg 24h ${formatNumber(averageOnline24h, 1)}` : '';
        return `<span class="status status-failed"${reason}>Offline</span>` +
            (avg ? `<br><small>${esc(avg)}</small>` : '');
    }

    const players = status.playersOnline != null
        ? `${status.playersOnline}${status.playersMax != null ? '/' + status.playersMax : ''}`
        : '';
    const latency = status.latencyMs != null ? `${status.latencyMs} ms` : '';
    const live = [players, latency].filter(Boolean).join(' · ');
    const tps = status.tps != null ? `TPS ${formatNumber(status.tps, 1)}` : '';
    const uptime = status.uptimeSeconds ?? status.apiUptimeSeconds;
    const up = uptime != null ? `up ${fmtPlayTime(uptime)}` : '';
    const metrics = [tps, up].filter(Boolean).join(' · ');
    const avg = averageOnline24h != null ? `avg 24h ${formatNumber(averageOnline24h, 1)}` : '';
    const title = [status.versionName, status.motd].filter(Boolean).join(' — ');
    const stale = status.metricsError
        ? `<br><small class="stats-stale" title="${esc(status.metricsError)}">metrics stale</small>`
        : '';

    return `<span class="status status-active"${title ? ` title="${esc(title)}"` : ''}>Online</span>` +
        (live ? `<br><small>${esc(live)}</small>` : '') +
        (metrics ? `<br><small>${esc(metrics)}</small>` : '') +
        (avg ? `<br><small>${esc(avg)}</small>` : '') +
        stale;
}

function formatNumber(value, decimals) {
    if (value === null || value === undefined || isNaN(Number(value))) return '—';
    return Number(value).toFixed(decimals);
}

function serverActions(server) {
    const buttons = [];
    if (can('servers.view')) {
        buttons.push(`<button class="btn btn-sm" data-action="server-stats" data-id="${server.id}">Stats</button>`);
    }
    if (can('servers.edit')) {
        buttons.push(`<button class="btn btn-sm" data-action="ping-server" data-id="${server.id}">Ping</button>`);
        buttons.push(`<button class="btn btn-sm" data-action="edit-server" data-id="${server.id}">Edit</button>`);
        buttons.push(`<button class="btn btn-sm btn-danger" data-action="delete-server" data-id="${server.id}">Delete</button>`);
    }
    return buttons.length ? buttons.join(' ') : '—';
}

async function pingServer(id) {
    try {
        const status = await api(`/admin/servers/${id}/ping`, { method: 'POST' });
        if (status.isOnline) {
            const players = status.playersMax != null
                ? `${status.playersOnline ?? '?'}/${status.playersMax}`
                : `${status.playersOnline ?? '?'}`;
            const extras = [
                status.tps != null ? `TPS ${formatNumber(status.tps, 1)}` : '',
                (status.uptimeSeconds ?? status.apiUptimeSeconds) != null
                    ? `up ${fmtUptime(status.uptimeSeconds ?? status.apiUptimeSeconds)}`
                    : ''
            ].filter(Boolean).join(', ');
            toast('success', `${status.serverName}: online, ${players} players, ${status.latencyMs ?? '?'} ms${extras ? ', ' + extras : ''}`);
        } else {
            toast('error', `${status.serverName}: ${status.lastError || 'offline'}`);
        }
        await loadServers();
    } catch (e) {
        toast('error', 'Ping failed: ' + e.message);
    }
}

function fmtUptime(seconds) {
    if (seconds === null || seconds === undefined) return '—';
    const total = Math.max(0, Math.floor(Number(seconds) || 0));
    const days = Math.floor(total / 86400);
    const hours = Math.floor((total % 86400) / 3600);
    const minutes = Math.floor((total % 3600) / 60);
    if (days > 0) return `${days}d ${hours}h`;
    if (hours > 0) return `${hours}h ${minutes}m`;
    if (minutes > 0) return `${minutes}m`;
    return `${total}s`;
}

function statCard(label, value, hint) {
    return `<div class="stat-card">
        <h3>${esc(label)}</h3>
        <p>${esc(value)}</p>
        ${hint ? `<small class="stat-hint">${esc(hint)}</small>` : ''}
    </div>`;
}

async function serverStats(id, hours) {
    hours = Number(hours) || 24;
    showModal('<h3>Server statistics</h3><p class="muted">Loading…</p>');
    document.getElementById('modal').classList.add('wide');

    try {
        const stats = await api(`/admin/servers/${id}/stats?hours=${hours}`);
        renderServerStats(stats, hours);
    } catch (e) {
        showModal(`<h3>Server statistics</h3>
            <p class="stats-alert">${esc(e.message)}</p>
            <div class="btn-group"><button class="btn" data-action="close-modal">Close</button></div>`);
        document.getElementById('modal').classList.add('wide');
    }
}

function renderServerStats(stats, hours) {
    const summary = stats.summary || {};
    const uptime = stats.uptimeSeconds ?? stats.apiUptimeSeconds;
    const uptimeHint = stats.uptimeSeconds != null ? 'process uptime' : 'API-observed online time';
    const windowLabel = hours === 168 ? '7 days' : `${hours} hour${hours === 1 ? '' : 's'}`;
    const stateClass = stats.isOnline ? 'status-active' : 'status-failed';
    const metricsNote = !stats.metricsConfigured
        ? '<p class="hint">TPS and process uptime need a Prometheus exporter URL. Set it in <strong>Edit</strong>; players and latency are still collected over SLP.</p>'
        : (stats.metricsError
            ? `<p class="stats-alert">Metrics: ${esc(stats.metricsError)}</p>`
            : '');

    const html = `
        <h3>${esc(stats.serverName)} <span class="status ${stateClass}">${stats.isOnline ? 'Online' : 'Offline'}</span></h3>
        <p class="muted">${esc(stats.address)} · ${esc(windowLabel)} window · ${summary.sampleCount || 0} samples</p>
        ${metricsNote}

        <div class="stats-grid server-stats-cards">
            ${statCard('Players', `${stats.playersOnline ?? '—'} / ${stats.playersMax ?? '—'}`, 'current')}
            ${statCard('TPS', formatNumber(stats.tps, 1), 'current')}
            ${statCard('MSPT', formatNumber(stats.mspt, 1), 'milliseconds per tick')}
            ${statCard('Uptime', fmtUptime(uptime), uptimeHint)}
            ${statCard('Average online', formatNumber(summary.averageOnline, 1), windowLabel)}
            ${statCard('Peak online', summary.peakOnline ?? '—', windowLabel)}
            ${statCard('Uptime', summary.uptimePercent != null ? `${formatNumber(summary.uptimePercent, 1)}%` : '—', `${windowLabel} online share`)}
            ${statCard('Average TPS', formatNumber(summary.averageTps, 1), summary.minTps != null ? `min ${formatNumber(summary.minTps, 1)}` : windowLabel)}
            ${statCard('Latency', stats.latencyMs != null ? `${stats.latencyMs} ms` : '—', 'last SLP check')}
        </div>

        <div class="stats-charts">
            <div class="stats-chart"><h4>Players online</h4><div id="stats-chart-players"></div></div>
            <div class="stats-chart"><h4>TPS</h4><div id="stats-chart-tps"></div></div>
            <div class="stats-chart"><h4>Uptime</h4><div id="stats-chart-uptime"></div></div>
            <div class="stats-chart"><h4>Latency</h4><div id="stats-chart-latency"></div></div>
        </div>

        <div class="detail-grid stats-details">
            <div><span class="detail-label">Version</span>${esc(stats.versionName || '—')}</div>
            <div><span class="detail-label">MOTD</span>${esc(stats.motd || '—')}</div>
            <div><span class="detail-label">Online since</span>${stats.onlineSince ? fmtDate(stats.onlineSince) : '—'}</div>
            <div><span class="detail-label">Last check</span>${fmtDate(stats.lastCheckedAt)}</div>
            <div><span class="detail-label">Metrics checked</span>${fmtDate(stats.metricsCheckedAt)}</div>
            <div><span class="detail-label">Metrics last success</span>${fmtDate(stats.metricsLastSuccessAt)}</div>
            <div><span class="detail-label">Metrics URL</span>${esc(stats.metricsUrl || 'not configured')}</div>
            <div><span class="detail-label">Metrics error</span>${esc(stats.metricsError || '—')}</div>
        </div>

        <div class="stats-window">
            <span class="muted">Window:</span>
            ${[[1, '1h'], [6, '6h'], [24, '24h'], [168, '7d']].map(([value, label]) =>
                `<button class="btn btn-sm ${value === hours ? 'btn-primary' : ''}" data-action="server-stats-window" data-id="${stats.serverId}" data-hours="${value}">${label}</button>`
            ).join('')}
            <span class="spacer"></span>
            ${can('servers.edit')
                ? `<button class="btn btn-sm btn-primary" data-action="refresh-server-stats" data-id="${stats.serverId}" data-hours="${hours}">Refresh now</button>`
                : ''}
        </div>
        <div class="btn-group">
            <button class="btn" data-action="close-modal">Close</button>
        </div>
    `;

    showModal(html);
    document.getElementById('modal').classList.add('wide');

    const maxPlayers = stats.playersMax && stats.playersMax > 0 ? stats.playersMax : null;
    renderStatsChart('stats-chart-players', stats.series, p => p.playersOnline, {
        color: '#C76029',
        min: 0,
        max: maxPlayers,
        format: v => String(Math.round(v))
    });
    renderStatsChart('stats-chart-tps', stats.series, p => p.tps, {
        color: '#4CAF50',
        min: 0,
        max: 20,
        format: v => formatNumber(v, 1)
    });
    renderStatsChart('stats-chart-uptime', stats.series, p => {
        const value = p.uptimeSeconds ?? p.apiUptimeSeconds;
        return value != null ? value / 3600 : null;
    }, {
        color: '#5B9BD5',
        min: 0,
        format: v => `${formatNumber(v, 1)}h`
    });
    renderStatsChart('stats-chart-latency', stats.series, p => p.latencyMs, {
        color: '#E0A800',
        min: 0,
        format: v => `${Math.round(v)} ms`
    });
}

async function refreshServerStats(id, hours) {
    const button = document.querySelector('#modal-body [data-action="refresh-server-stats"]');
    if (button) {
        button.disabled = true;
        button.textContent = 'Refreshing…';
    }

    try {
        const stats = await api(`/admin/servers/${id}/stats/refresh?hours=${hours}`, { method: 'POST' });
        renderServerStats(stats, Number(hours) || 24);
        await loadServers();
        toast('success', 'Server statistics refreshed.');
    } catch (e) {
        toast('error', 'Stats refresh failed: ' + e.message);
        if (button) {
            button.disabled = false;
            button.textContent = 'Refresh now';
        }
    }
}

function renderStatsChart(containerId, points, getValue, options) {
    const el = document.getElementById(containerId);
    if (!el) return;

    const data = (points || [])
        .map(p => ({ t: Number(p.timestamp) * 1000, v: getValue(p) }))
        .filter(p => Number.isFinite(p.t));
    const present = data.filter(p => p.v !== null && p.v !== undefined && Number.isFinite(Number(p.v)));
    if (!present.length) {
        el.innerHTML = '<div class="chart-empty">No samples yet</div>';
        return;
    }

    const width = 680;
    const height = 190;
    const pad = { left: 46, right: 14, top: 12, bottom: 24 };
    const minT = data[0].t;
    const maxT = data[data.length - 1].t;
    const values = present.map(p => Number(p.v));
    let minV = options.min != null ? options.min : Math.min(...values);
    let maxV = options.max != null ? options.max : Math.max(...values);
    if (maxV <= minV) maxV = minV + 1;

    if (options.min == null) {
        const padV = (maxV - minV) * 0.08;
        minV -= padV;
        maxV += padV;
    }

    const plotW = width - pad.left - pad.right;
    const plotH = height - pad.top - pad.bottom;
    const x = t => pad.left + (maxT === minT ? plotW / 2 : ((t - minT) / (maxT - minT)) * plotW);
    const y = v => pad.top + (1 - ((v - minV) / (maxV - minV))) * plotH;
    const format = options.format || (v => formatNumber(v, 1));
    const span = maxT - minT;

    const grid = [0, 0.25, 0.5, 0.75, 1].map(ratio => {
        const gy = pad.top + plotH * ratio;
        const value = maxV - (maxV - minV) * ratio;
        return `<line class="chart-grid" x1="${pad.left}" y1="${gy}" x2="${width - pad.right}" y2="${gy}"/>` +
            `<text class="chart-axis" x="${pad.left - 6}" y="${gy + 3}" text-anchor="end">${esc(format(value))}</text>`;
    }).join('');

    let path = '';
    let drawing = false;
    for (const point of data) {
        if (point.v === null || point.v === undefined || !Number.isFinite(Number(point.v))) {
            drawing = false;
            continue;
        }

        const px = x(point.t);
        const py = y(Number(point.v));
        path += `${drawing ? ' L' : ' M'}${px.toFixed(1)},${py.toFixed(1)}`;
        drawing = true;
    }

    const last = present[present.length - 1];
    const lastX = x(last.t);
    const lastY = y(Number(last.v));
    const timeLabel = value => fmtChartTime(value, span);

    el.innerHTML = `<svg viewBox="0 0 ${width} ${height}" role="img" aria-label="statistics chart" style="color: ${options.color || '#C76029'}">
        ${grid}
        <path d="${path}" fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>
        <circle cx="${lastX.toFixed(1)}" cy="${lastY.toFixed(1)}" r="3.5" fill="currentColor"/>
        <text class="chart-last" x="${lastX.toFixed(1)}" y="${Math.max(12, lastY - 8).toFixed(1)}" text-anchor="end">${esc(format(Number(last.v)))}</text>
        <text class="chart-axis" x="${pad.left}" y="${height - 5}" text-anchor="start">${esc(timeLabel(minT))}</text>
        <text class="chart-axis" x="${width - pad.right}" y="${height - 5}" text-anchor="end">${esc(timeLabel(maxT))}</text>
    </svg>`;
}

function fmtChartTime(value, spanMs) {
    const date = tzDate(value);
    if (!date) return '';
    if (spanMs > 2 * 86400000) {
        return fmtInZone(date, { month: 'short', day: 'numeric' });
    }
    return fmtInZone(date, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
}

// ---------- presets ----------

async function loadPresets() {
    try {
        const presets = await api('/admin/presets');
        const tbody = document.querySelector('#presets-table tbody');

        if (!presets || !presets.length) {
            tbody.innerHTML = '<tr><td colspan="7">No presets yet. Use "Add Preset" to create one.</td></tr>';
            return;
        }

        tbody.innerHTML = presets.map(p => `
            <tr>
                <td>${p.id}</td>
                <td>${esc(p.name)}</td>
                <td>${esc(p.gameVersion)}</td>
                <td>${esc(p.loaderType)}</td>
                <td>${esc(p.loaderVersion || '')}</td>
                <td>${(p.mods || []).length}</td>
                <td>
                    <button class="btn btn-sm" data-action="edit-preset" data-id="${p.id}">Edit</button>
                    <button class="btn btn-sm" data-action="manage-preset-mods" data-id="${p.id}">Mods</button>
                    <button class="btn btn-sm btn-danger" data-action="delete-preset" data-id="${p.id}">Delete</button>
                </td>
            </tr>
        `).join('');
    } catch (e) {
        console.error(e);
        toast('error', 'Failed to load presets: ' + e.message);
    }
}

async function editPreset(id) {
    let preset;
    try {
        preset = await api(`/admin/presets/${id}`);
    } catch (e) {
        toast('error', e.message);
        return;
    }
    showModal(`
        <h3>Edit Preset</h3>
        <div class="form-group">
            <label>Name</label>
            <input type="text" id="preset-name" value="${esc(preset.name)}">
        </div>
        <div class="form-group">
            <label>Minecraft Version</label>
            <input type="text" id="preset-game-version" value="${esc(preset.gameVersion)}">
        </div>
        <div class="form-group">
            <label>Loader</label>
            <select id="preset-loader-type">
                ${LOADER_OPTIONS.map(l => `<option value="${l}" ${l === preset.loaderType ? 'selected' : ''}>${l}</option>`).join('')}
            </select>
        </div>
        <div class="form-group">
            <label>Loader Version</label>
            <input type="text" id="preset-loader-version" value="${esc(preset.loaderVersion || '')}">
        </div>
        <button class="btn btn-primary" data-action="save-preset" data-id="${id}">Save</button>
    `);
}

async function savePreset(id) {
    const data = {
        name: val('preset-name'),
        gameVersion: val('preset-game-version'),
        loaderType: val('preset-loader-type'),
        loaderVersion: val('preset-loader-version') || null
    };
    try {
        await api(`/admin/presets/${id}`, { method: 'PUT', body: JSON.stringify(data) });
        closeModal();
        toast('success', 'Preset saved.');
        loadPresets();
    } catch (e) {
        toast('error', e.message);
    }
}

async function deletePreset(id) {
    if (!confirm('Delete this preset?')) return;
    try {
        await api(`/admin/presets/${id}`, { method: 'DELETE' });
        toast('success', 'Preset deleted.');
        loadPresets();
    } catch (e) {
        toast('error', e.message);
    }
}

async function managePresetMods(presetId) {
    let mods;
    try {
        mods = await api(`/admin/presets/${presetId}/mods`);
    } catch (e) {
        toast('error', e.message);
        return;
    }
    showModal(`
        <h3>Manage Mods</h3>
        <div class="form-group">
            <label>Search Modrinth</label>
            <input type="text" id="modrinth-search" placeholder="Search mods...">
            <button class="btn btn-sm" data-action="search-modrinth" data-id="${presetId}">Search</button>
        </div>
        <div id="modrinth-results"></div>
        <h4>Current Mods</h4>
        <table class="table">
            <thead><tr><th>Name</th><th>Type</th><th>Folder</th><th>Status</th><th>Actions</th></tr></thead>
            <tbody>
                ${mods.map(m => `
                    <tr>
                        <td>${esc(m.modrinthSlugOrId || m.customFileName || '')}</td>
                        <td>${esc(m.sourceType)}</td>
                        <td>${esc(m.targetFolder)}</td>
                        <td><span class="status ${m.isEnabled ? 'status-active' : 'status-inactive'}">${m.isEnabled ? 'Enabled' : 'Disabled'}</span></td>
                        <td>
                            <button class="btn btn-sm" data-action="toggle-mod" data-preset-id="${presetId}" data-mod-id="${esc(m.id)}">${m.isEnabled ? 'Disable' : 'Enable'}</button>
                            <button class="btn btn-sm btn-danger" data-action="delete-mod" data-preset-id="${presetId}" data-mod-id="${esc(m.id)}">Delete</button>
                        </td>
                    </tr>
                `).join('')}
            </tbody>
        </table>
        <h4>Upload Custom Mod</h4>
        <div class="form-group">
            <label>File (.jar for mods, .zip for shaderpacks)</label>
            <input type="file" id="custom-mod-file" accept=".jar,.zip">
        </div>
        <div class="form-group">
            <label>Target Folder</label>
            <select id="custom-mod-folder">
                <option value="mods">mods</option>
                <option value="shaderpacks">shaderpacks</option>
                <option value="resourcepacks">resourcepacks</option>
            </select>
        </div>
        <button class="btn btn-primary" data-action="upload-custom-mod" data-id="${presetId}">Upload</button>
    `);
}

async function searchModrinth(presetId) {
    const query = val('modrinth-search');
    if (!query) {
        toast('info', 'Type a mod name to search Modrinth.');
        return;
    }

    const btnEl = document.querySelector('#modrinth-search + button');
    if (btnEl) { btnEl.disabled = true; btnEl.textContent = 'Searching…'; }

    try {
        const results = await api(`/admin/modrinth/search?query=${encodeURIComponent(query)}&mcVersion=1.21.1&loader=fabric`);
        const container = document.getElementById('modrinth-results');
        if (!container) return;
        if (!results.hits || !results.hits.length) {
            container.innerHTML = '<p class="hint">No Modrinth projects matched your search.</p>';
            return;
        }
        container.innerHTML = '<table class="table"><thead><tr><th>Name</th><th>Description</th><th>Actions</th></tr></thead><tbody>' +
            results.hits.map(h => `
                <tr>
                    <td>${esc(h.title)}</td>
                    <td>${esc(h.description)}</td>
                    <td><button class="btn btn-sm" data-action="add-modrinth-mod" data-preset-id="${presetId}" data-slug="${esc(h.slug)}">Add</button></td>
                </tr>
            `).join('') + '</tbody></table>';
    } catch (e) {
        toast('error', e.message);
    } finally {
        if (btnEl) { btnEl.disabled = false; btnEl.textContent = 'Search'; }
    }
}

async function addModrinthMod(el) {
    const presetId = el && el.dataset ? el.dataset.presetId : '';
    const slug = el && el.dataset ? (el.dataset.slug || '') : '';
    if (!presetId || !slug) return;

    try {
        await api(`/admin/presets/${presetId}/mods/modrinth`, {
            method: 'POST',
            body: JSON.stringify({ slugOrId: slug, targetFolder: 'mods' })
        });
        toast('success', `Mod "${slug}" added to the preset.`);
        managePresetMods(presetId);
    } catch (e) {
        toast('error', e.message);
    }
}

async function togglePresetMod(el) {
    const presetId = el && el.dataset ? el.dataset.presetId : '';
    const modId = el && el.dataset ? el.dataset.modId : '';
    if (!presetId || !modId) return;

    try {
        await api(`/admin/presets/${presetId}/mods/${modId}/toggle`, { method: 'PATCH', body: '{}' });
        managePresetMods(presetId);
    } catch (e) {
        toast('error', e.message);
    }
}

async function deletePresetMod(el) {
    const presetId = el && el.dataset ? el.dataset.presetId : '';
    const modId = el && el.dataset ? el.dataset.modId : '';
    if (!presetId || !modId) return;
    if (!confirm('Delete this mod?')) return;
    try {
        await api(`/admin/presets/${presetId}/mods/${modId}`, { method: 'DELETE' });
        toast('success', 'Mod removed from the preset.');
        managePresetMods(presetId);
    } catch (e) {
        toast('error', e.message);
    }
}

async function uploadCustomMod(presetId) {
    const fileInput = document.getElementById('custom-mod-file');
    if (!fileInput.files.length) {
        toast('error', 'Choose a file to upload first.');
        return;
    }
    try {
        const formData = new FormData();
        formData.append('file', fileInput.files[0]);
        formData.append('targetFolder', val('custom-mod-folder'));
        await api(`/admin/presets/${presetId}/mods/custom`, { method: 'POST', body: formData });
        toast('success', 'Custom file uploaded.');
        managePresetMods(presetId);
    } catch (e) {
        toast('error', e.message);
    }
}

document.getElementById('add-preset-btn').addEventListener('click', () => {
    showModal(`
        <h3>Add Preset</h3>
        <div class="form-group">
            <label>Name</label>
            <input type="text" id="preset-name" placeholder="My Preset">
        </div>
        <div class="form-group">
            <label>Minecraft Version</label>
            <input type="text" id="preset-game-version" placeholder="1.21.1">
        </div>
        <div class="form-group">
            <label>Loader</label>
            <select id="preset-loader-type">
                ${LOADER_OPTIONS.map(l => `<option value="${l}">${l}</option>`).join('')}
            </select>
        </div>
        <div class="form-group">
            <label>Loader Version</label>
            <input type="text" id="preset-loader-version" placeholder="0.19.5">
        </div>
        <button class="btn btn-primary" data-action="create-preset">Create</button>
    `);
});

async function createPreset() {
    const data = {
        name: val('preset-name'),
        gameVersion: val('preset-game-version'),
        loaderType: val('preset-loader-type'),
        loaderVersion: val('preset-loader-version') || null
    };
    try {
        await api('/admin/presets', { method: 'POST', body: JSON.stringify(data) });
        closeModal();
        toast('success', 'Preset created.');
        loadPresets();
    } catch (e) {
        toast('error', e.message);
    }
}

const LOADER_OPTIONS = ['vanilla', 'fabric', 'forge', 'neoforge'];

// ---------- version auto-discovery ----------
//
// Loader, Minecraft and loader-build versions all come from the API
// (/versions/minecraft and /versions/loader), so nothing has to be typed by hand.
// The API returns every list newest-first and flags the recommended entry.

function versionOptions(list, preferred, emptyLabel) {
    const versions = Array.isArray(list) ? list.slice() : [];
    const wanted = preferred === null || preferred === undefined ? '' : String(preferred);

    // Keep a stored (possibly hand-entered) value selectable while editing an existing record.
    if (wanted && !versions.some(v => String(v.version) === wanted)) {
        versions.unshift({ version: wanted, type: 'current', recommended: false });
    }

    const options = [];
    if (emptyLabel) options.push(`<option value="">${esc(emptyLabel)}</option>`);

    if (!versions.length) {
        return options.length ? options.join('') : '<option value="">(no versions available)</option>';
    }

    const chosen = wanted || String((versions.find(v => v.recommended) || versions[0]).version);

    for (const v of versions) {
        const note = v.recommended ? 'recommended' : (v.type && v.type !== 'release' ? v.type : '');
        options.push(
            `<option value="${esc(v.version)}" ${String(v.version) === chosen ? 'selected' : ''}>` +
            `${esc(v.version)}${note ? ` (${esc(note)})` : ''}</option>`
        );
    }

    return options.join('');
}

function showVersionsHint(prefix, message) {
    const el = document.getElementById(`${prefix}-versions-hint`);
    if (!el) return;
    el.textContent = message || '';
    el.style.display = message ? '' : 'none';
}

// Wires the Loader -> Minecraft version -> loader build cascade inside a modal.
// `prefix` is "server" or "build"; `initial` keeps stored values selected while editing;
// `onChange` (optional) fires whenever the chosen versions change, so modal code can react.
function initVersionPickers(prefix, initial, onChange) {
    const loaderEl = document.getElementById(`${prefix}-loader`);
    const versionEl = document.getElementById(`${prefix}-version`);
    const loaderVersionEl = document.getElementById(`${prefix}-loader-version`);
    const prereleaseEl = document.getElementById(`${prefix}-prerelease`);
    if (!loaderEl || !versionEl || !loaderVersionEl) return;

    const settings = initial || {};
    if (onChange) settings.onChange = onChange;
    let token = 0;

    const currentLoader = () => (loaderEl.value || 'vanilla').toLowerCase();
    const withPrerelease = () => !!(prereleaseEl && prereleaseEl.checked);

    // Loader, Minecraft version and the "prerelease" checkbox can all fire requests at once, so
    // every DOM write is guarded by the token of the request that started it.
    async function loadMinecraft(preferred, mine) {
        versionEl.innerHTML = '<option value="">loading…</option>';
        let res = null;
        let error = null;
        try {
            res = await api(`/versions/minecraft?loader=${encodeURIComponent(currentLoader())}&includePrerelease=${withPrerelease()}`);
        } catch (e) {
            error = e;
        }
        if (token !== mine) return; // a newer selection won

        if (error) {
            versionEl.innerHTML = versionOptions([], preferred);
            showVersionsHint(prefix, 'Could not load Minecraft versions: ' + error.message);
            settings.onChange && settings.onChange();
            return;
        }

        versionEl.innerHTML = versionOptions(res && res.versions, preferred);
        showVersionsHint(prefix, res && res.message);
        settings.onChange && settings.onChange();
    }

    async function loadBuilds(preferred, mine) {
        const mcVersion = String(versionEl.value || '').trim();
        const loader = currentLoader();

        if (!mcVersion) {
            loaderVersionEl.innerHTML = '<option value="">choose a Minecraft version first</option>';
            settings.onChange && settings.onChange();
            return;
        }

        if (loader === 'vanilla') {
            loaderVersionEl.innerHTML = versionOptions([], '', 'not needed for vanilla');
            settings.onChange && settings.onChange();
            return;
        }

        loaderVersionEl.innerHTML = '<option value="">loading…</option>';
        let res = null;
        let error = null;
        try {
            res = await api(`/versions/loader?loader=${encodeURIComponent(loader)}&mcVersion=${encodeURIComponent(mcVersion)}&includePrerelease=${withPrerelease()}`);
        } catch (e) {
            error = e;
        }
        if (token !== mine) return; // a newer selection won

        if (error) {
            loaderVersionEl.innerHTML = versionOptions([], preferred, 'latest (automatic)');
            showVersionsHint(prefix, `Could not load ${loader} builds: ` + error.message);
            settings.onChange && settings.onChange();
            return;
        }

        const versions = (res && res.versions) || [];
        loaderVersionEl.innerHTML = versionOptions(versions, preferred, 'latest (automatic)');

        if (versions.length) {
            showVersionsHint(prefix, '');
        } else {
            showVersionsHint(prefix, (res && res.message)
                || `No ${loader} builds listed for Minecraft ${mcVersion}; the newest one will be used automatically.`);
        }
        settings.onChange && settings.onChange();
    }

    async function refreshMinecraft(preferredMc, preferredBuild) {
        const mine = ++token;
        await loadMinecraft(preferredMc || '', mine);
        if (token !== mine) return; // a newer selection won
        await loadBuilds(preferredBuild || '', mine);
    }

    async function refreshBuilds(preferred) {
        const mine = ++token;
        await loadBuilds(preferred || '', mine);
    }

    loaderEl.addEventListener('change', () => refreshMinecraft('', ''));
    versionEl.addEventListener('change', () => refreshBuilds(''));
    if (prereleaseEl) prereleaseEl.addEventListener('change', () => refreshMinecraft(versionEl.value, ''));

    refreshMinecraft(settings.mcVersion || '', settings.loaderVersion || '');
}

function serverModal(server, builds, authKeys) {
    const s = server || {};
    const c = s.config || {};
    const isEdit = s.id !== undefined && s.id !== null;
    const selected = (s.loaderType || 'vanilla').toLowerCase();

    serverBuilds = builds || [];
    const serverAuthKeys = authKeys || [];

    const options = LOADER_OPTIONS.map(l =>
        `<option value="${l}" ${l === selected ? 'selected' : ''}>${l}</option>`
    ).join('');

    showModal(`
        <h3>${isEdit ? 'Edit Server #' + esc(s.id) : 'Add Server'}</h3>
        <div class="form-group">
            <label>Server Name</label>
            <input type="text" id="server-name" placeholder="My Server" value="${esc(s.serverName)}">
        </div>
        <div class="form-group">
            <label>Loader</label>
            <select id="server-loader">${options}</select>
        </div>
        <div class="form-group">
            <label>Minecraft Version</label>
            <select id="server-version"><option value="">loading…</option></select>
        </div>
        <div class="form-group">
            <label>Loader Version</label>
            <select id="server-loader-version"><option value="">loading…</option></select>
        </div>
        <div class="form-group check-row">
            <input type="checkbox" id="server-prerelease">
            <label for="server-prerelease" class="inline">Include beta / snapshot versions</label>
        </div>
        <p class="hint" id="server-versions-hint" style="display:none"></p>
        <div class="form-group">
            <label>Client Build (manifest)</label>
            <select id="server-build"><option value="">loading…</option></select>
        </div>
        <p class="hint" id="server-build-hint" style="display:none"></p>
        <div class="form-group">
            <label>IP / Host</label>
            <input type="text" id="server-ip" placeholder="play.example.com" value="${esc(s.ipAddress)}">
        </div>
        <div class="form-group">
            <label>Metrics URL (optional)</label>
            <input type="text" id="server-metrics-url" placeholder="https://play.example.com:49155/metrics" value="${esc(s.metricsUrl || '')}">
            <p class="hint">Prometheus exporter endpoint. Provides TPS, MSPT and process uptime; without it only Server List Ping data is collected.</p>
        </div>
        <div id="server-auth-keys-section" class="form-group"></div>
        <div class="form-group check-row">
            <input type="checkbox" id="server-metrics-insecure" ${s.metricsSkipTlsVerify ? 'checked' : ''}>
            <label for="server-metrics-insecure" class="inline">Allow self-signed certificate</label>
        </div>
        <div class="form-group check-row">
            <input type="checkbox" id="server-active" ${s.isActive === false ? '' : 'checked'}>
            <label for="server-active" class="inline">Visible to players</label>
        </div>
        <div class="btn-group">
            <button class="btn btn-primary" data-action="save-server" data-id="${isEdit ? s.id : ''}">Save</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);

    renderServerAuthKeys(isEdit ? s.id : null, serverAuthKeys);

    // Keep the "Client Build" choice across the async version loads, and re-render it whenever
    // the chosen MC / loader versions change so the "Auto" option reflects the matching build.
    let serverBuildChoice = (s.buildId === null || s.buildId === undefined) ? '__auto__'
        : (s.buildId === '' ? '__none__' : s.buildId);
    initVersionPickers('server', { mcVersion: s.appVersion, loaderVersion: c.loaderVersion }, () => renderServerBuildPicker(serverBuildChoice));
    renderServerBuildPicker(serverBuildChoice);
    const buildEl = document.getElementById('server-build');
    if (buildEl) buildEl.addEventListener('change', () => { serverBuildChoice = buildEl.value; });
}

function renderServerAuthKeys(serverId, keys) {
    const host = document.getElementById('server-auth-keys-section');
    if (!host) return;

    if (!serverId) {
        host.innerHTML = '<p class="hint">Save the server first, then register its Ed25519 auth key.</p>';
        return;
    }

    const rows = (keys || []).map(k => {
        const status = k.isActive
            ? '<span class="status status-active">Active</span>'
            : '<span class="status status-inactive">Revoked</span>';
        const action = k.isActive
            ? `<button class="btn btn-sm btn-danger" data-action="revoke-server-auth-key"
                       data-server="${serverId}" data-fingerprint="${esc(k.fingerprint)}">Revoke</button>`
            : '—';
        return `<tr>
            <td><code title="${esc(k.fingerprint)}">${esc(String(k.fingerprint).slice(0, 16))}…</code>
                ${k.label ? `<br><small class="muted">${esc(k.label)}</small>` : ''}</td>
            <td>${status}</td>
            <td>${esc(fmtDate(k.createdAt))}<br><small class="muted">${esc(k.createdBy || '')}</small></td>
            <td>${action}</td>
        </tr>`;
    }).join('');

    host.innerHTML = `
        <label>Server auth keys (Ed25519)</label>
        <p class="hint">The game server signs its v3 auth challenge with the matching private key. Register the public key here; rotate by adding a new key and revoking the old one.</p>
        ${rows
            ? `<table class="report-files">
                   <thead><tr><th>Fingerprint</th><th>Status</th><th>Created</th><th></th></tr></thead>
                   <tbody>${rows}</tbody>
               </table>`
            : '<p class="muted">No auth keys registered.</p>'}
        <div class="form-group">
            <label for="server-auth-key-public">New Ed25519 public key (base64url or hex)</label>
            <input type="text" id="server-auth-key-public" autocomplete="off" spellcheck="false">
        </div>
        <div class="form-group">
            <label for="server-auth-key-label">Key label (optional)</label>
            <input type="text" id="server-auth-key-label" maxlength="100">
        </div>
        <button class="btn btn-sm" data-action="add-server-auth-key" data-id="${serverId}">Add auth key</button>
    `;
}

async function refreshServerAuthKeys(serverId) {
    try {
        const data = await api(`/admin/servers/${serverId}/auth-keys`);
        renderServerAuthKeys(serverId, data?.keys || []);
    } catch (e) {
        toast('error', 'Failed to load server auth keys: ' + e.message);
    }
}

async function addServerAuthKey(serverId) {
    const publicKey = val('server-auth-key-public').trim();
    const label = val('server-auth-key-label').trim();
    if (!publicKey) {
        toast('error', 'Paste the Ed25519 public key first.');
        return;
    }

    try {
        await api(`/admin/servers/${serverId}/auth-keys`, {
            method: 'POST',
            body: JSON.stringify({ publicKey, label: label || null })
        });
        toast('success', 'Server auth key registered.');
        await refreshServerAuthKeys(serverId);
    } catch (e) {
        toast('error', e.message);
    }
}

async function revokeServerAuthKey(serverId, fingerprint) {
    if (!confirm('Revoke this server auth key? The server will not be able to issue proofs with it anymore.')) return;
    try {
        await api(`/admin/servers/${serverId}/auth-keys/${encodeURIComponent(fingerprint)}`, {
            method: 'DELETE'
        });
        toast('success', 'Server auth key revoked.');
        await refreshServerAuthKeys(serverId);
    } catch (e) {
        toast('error', e.message);
    }
}

async function fetchCompletedBuilds() {
    const page = await api('/builds?page=1&pageSize=100&status=completed');
    return (page && page.items) || [];
}

async function addServer() {
    try {
        const builds = await fetchCompletedBuilds();
        serverModal(null, builds);
    } catch (e) {
        // The build picker is optional - open the modal anyway.
        serverModal(null, []);
    }
}

async function editServer(id) {
    try {
        // Single server endpoint also returns config + build manifest straight from the database.
        const [server, builds, authKeys] = await Promise.all([
            api(`/admin/servers/${id}`),
            fetchCompletedBuilds(),
            api(`/admin/servers/${id}/auth-keys`).catch(() => ({ keys: [] }))
        ]);
        serverModal(server, builds, authKeys?.keys || []);
    } catch (e) {
        toast('error', 'Failed to load server: ' + e.message);
    }
}

async function saveServer(id) {
    const buildEl = document.getElementById('server-build');
    let buildId;
    if (buildEl) {
        buildId = buildEl.value === '__auto__' ? null
            : (buildEl.value === '__none__' ? '' : buildEl.value);
    }
    const data = {
        serverName: val('server-name'),
        appVersion: val('server-version'),
        loaderType: val('server-loader'),
        ipAddress: val('server-ip'),
        metricsUrl: val('server-metrics-url'),
        metricsSkipTlsVerify: document.getElementById('server-metrics-insecure').checked,
        typeVersion: val('server-loader-version'),
        isActive: document.getElementById('server-active').checked,
        // null -> auto (newest matching build), '' -> no manifest, buildId -> pinned build.
        buildId
    };

    if (!data.serverName || !data.appVersion || !data.ipAddress) {
        toast('error', 'Server name, Minecraft version and IP are required.');
        return;
    }

    try {
        if (id) {
            await api(`/admin/servers/${id}`, { method: 'PUT', body: JSON.stringify(data) });
        } else {
            await api('/admin/servers', { method: 'POST', body: JSON.stringify(data) });
        }
        closeModal();
        toast('success', id ? 'Server saved.' : 'Server created.');
        await loadServers();
    } catch (e) {
        toast('error', e.message);
    }
}

async function deleteServer(id) {
    if (!confirm('Delete this server?')) return;
    try {
        await api(`/admin/servers/${id}`, { method: 'DELETE' });
        toast('success', 'Server deleted.');
        await loadServers();
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- builds ----------

function addBuild() {
    const options = LOADER_OPTIONS.map(l => `<option value="${l}">${l}</option>`).join('');
    showModal(`
        <h3>Create Build</h3>
        <div class="form-group">
            <label>Build Name</label>
            <input type="text" id="build-name" placeholder="Tech Pack">
        </div>
        <div class="form-group">
            <label>Loader</label>
            <select id="build-loader">${options}</select>
        </div>
        <div class="form-group">
            <label>Minecraft Version</label>
            <select id="build-version"><option value="">loading…</option></select>
        </div>
        <div class="form-group">
            <label>Loader Version</label>
            <select id="build-loader-version"><option value="">loading…</option></select>
        </div>
        <div class="form-group check-row">
            <input type="checkbox" id="build-prerelease">
            <label for="build-prerelease" class="inline">Include beta / snapshot versions</label>
        </div>
        <p class="hint" id="build-versions-hint" style="display:none"></p>
        <div class="btn-group">
            <button class="btn btn-primary" data-action="save-build">Create</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);

    initVersionPickers('build', {});
}

async function saveBuild() {
    const data = {
        name: val('build-name'),
        mcVersion: val('build-version'),
        loader: val('build-loader'),
        loaderVersion: val('build-loader-version') || null
    };

    if (!data.name || !data.mcVersion) {
        toast('error', 'Build name and Minecraft version are required.');
        return;
    }

    try {
        await api('/builds', { method: 'POST', body: JSON.stringify(data) });
        closeModal();
        toast('success', 'Build queued - track its progress in the table.');
        await loadBuilds(false, true);
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- modpack import (.mrpack / CurseForge zip) ----------

function importModpack() {
    showModal(`
        <h3>Import modpack</h3>
        <p class="muted">Modrinth by project slug/ID, or a local .mrpack / CurseForge .zip.</p>

        <div class="form-group">
            <label>Bind build to server (optional)</label>
            <select id="mp-server"><option value="">— none —</option></select>
        </div>
        <div class="form-group">
            <label>Build name (optional)</label>
            <input type="text" id="mp-name" placeholder="defaults to the modpack name">
        </div>

        <div class="mp-tabs" role="tablist">
            <button type="button" class="mp-tab active" data-action="mp-tab" data-tab="modrinth" role="tab" aria-selected="true">Modrinth</button>
            <button type="button" class="mp-tab" data-action="mp-tab" data-tab="file" role="tab" aria-selected="false">CurseForge / file</button>
        </div>

        <div id="mp-panel-modrinth" class="mp-panel">
            <div class="form-group">
                <label>Project slug or ID *</label>
                <input type="text" id="mp-slug" placeholder="fabulously-optimized">
            </div>
            <div class="form-group">
                <label>Version ID (optional — latest release is used)</label>
                <input type="text" id="mp-version-id" placeholder="e.g. abc123…">
            </div>
            <div class="btn-group">
                <button class="btn btn-primary" id="mp-modrinth-btn" data-action="import-modpack-modrinth">Import from Modrinth</button>
            </div>
        </div>

        <div id="mp-panel-file" class="mp-panel" hidden>
            <div class="form-group">
                <label>Modrinth .mrpack or CurseForge .zip, up to 1 GB</label>
                <input type="file" id="mp-file" accept=".mrpack,.zip,application/zip">
                <p class="hint">The format is detected from the archive contents, not the file name.
                CurseForge packs need <code>CurseForge__ApiKey</code> on the server.</p>
            </div>
            <div class="btn-group">
                <button class="btn btn-primary" id="mp-file-btn" data-action="import-modpack-file">Import file</button>
            </div>
        </div>

        <div class="btn-group">
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);

    loadModpackServers();
}

function switchModpackTab(tab) {
    document.querySelectorAll('.mp-tab').forEach(btn => {
        const active = btn.dataset.tab === tab;
        btn.classList.toggle('active', active);
        btn.setAttribute('aria-selected', active ? 'true' : 'false');
    });
    document.querySelectorAll('.mp-panel').forEach(panel => {
        panel.hidden = panel.id !== `mp-panel-${tab}`;
    });
    const focusId = tab === 'modrinth' ? 'mp-slug' : 'mp-file';
    document.getElementById(focusId)?.focus();
}

async function loadModpackServers() {
    try {
        const servers = await api('/admin/servers');
        const sel = document.getElementById('mp-server');
        if (!sel) return;
        sel.innerHTML = '<option value="">— none —</option>' +
            (servers || []).map(s => `<option value="${s.id}">${esc(s.serverName)}</option>`).join('');
    } catch (e) {
        console.error('Failed to load servers for binding:', e);
    }
}

function modpackServerId() {
    const sel = document.getElementById('mp-server');
    return sel && sel.value ? Number(sel.value) : null;
}

async function importModpackFromModrinth() {
    const slug = val('mp-slug');
    if (!slug) {
        toast('error', 'Enter a Modrinth project slug or ID.');
        return;
    }

    const btn = document.getElementById('mp-modrinth-btn');
    if (btn) { btn.disabled = true; btn.textContent = 'Downloading pack info…'; }

    try {
        const build = await api('/admin/builds/import-modpack/modrinth', {
            method: 'POST',
            body: JSON.stringify({
                name: val('mp-name') || null,
                slug: slug,
                versionId: val('mp-version-id') || null,
                serverId: modpackServerId()
            })
        });
        closeModal();
        await loadBuilds(false, true);
        toast('success', `Build queued: ${build.name} (${build.mcVersion}, ${build.loaderType}). Track it in the builds table.`);
    } catch (e) {
        toast('error', e.message);
    } finally {
        if (btn) { btn.disabled = false; btn.textContent = 'Import from Modrinth'; }
    }
}

async function importModpackFromFile() {
    const input = document.getElementById('mp-file');
    const file = input && input.files && input.files[0];
    if (!file) {
        toast('error', 'Choose a .mrpack or .zip file.');
        return;
    }
    if (!/(\.mrpack|\.zip)$/i.test(file.name)) {
        toast('error', 'Only .mrpack or .zip (CurseForge) files are accepted.');
        return;
    }

    const btn = document.getElementById('mp-file-btn');
    if (btn) { btn.disabled = true; btn.textContent = 'Uploading…'; }

    try {
        const fd = new FormData();
        fd.append('file', file);
        const name = val('mp-name');
        if (name) fd.append('name', name);
        const serverId = modpackServerId();
        if (serverId) fd.append('serverId', String(serverId));

        const build = await api('/admin/builds/import-modpack/file', { method: 'POST', body: fd });
        closeModal();
        await loadBuilds(false, true);
        toast('success', `Build queued: ${build.name} (${build.mcVersion}, ${build.loaderType}). Track it in the builds table.`);
    } catch (e) {
        toast('error', e.message);
    } finally {
        if (btn) { btn.disabled = false; btn.textContent = 'Import file'; }
    }
}

async function loadBuilds(silent = false, resetPage = false) {
    try {
        if (resetPage) buildsPage = 1;

        const params = new URLSearchParams({
            page: String(buildsPage),
            pageSize: String(buildsPageSize)
        });
        if (buildsStatus) params.set('status', buildsStatus);

        const data = await api('/builds?' + params.toString());
        const builds = (data && data.items) || [];
        buildsTotalPages = (data && data.totalPages) || 0;

        // A deletion may leave the current page empty; fall back to the last page.
        if (buildsPage > 1 && buildsTotalPages > 0 && buildsPage > buildsTotalPages) {
            buildsPage = buildsTotalPages;
            return loadBuilds(silent);
        }

        const tbody = document.querySelector('#builds-table tbody');
        updateBuildsPager(data);

        if (!builds.length) {
            tbody.innerHTML = buildsStatus
                ? '<tr><td colspan="8">No builds with this status.</td></tr>'
                : '<tr><td colspan="8">No builds yet. Use "Create Build" to queue one.</td></tr>';
            return;
        }

        tbody.innerHTML = builds.map(b => {
            const busy = b.status === 'downloading' || b.status === 'hashing' || b.status === 'pending';
            const canDelete = b.status === 'completed' || b.status === 'failed';
            const canEdit = b.status === 'completed';
            const error = cleanError(b.errorMessage);
            const progress = (b.status === 'downloading' || b.status === 'hashing')
                && b.progressPercent !== null && b.progressPercent !== undefined
                ? renderBuildProgress(b)
                : '';
            return `
            <tr>
                <td>${b.id}</td>
                <td>${esc(b.name)}${b.buildType === 'ModpackImport' ? ' <small class="muted">modpack</small>' : ''}</td>
                <td>${esc(b.mcVersion)}</td>
                <td>${esc(b.loaderType)}${b.loaderVersion ? ` <small>${esc(b.loaderVersion)}</small>` : ''}</td>
                <td>
                    <span class="status status-${esc(b.status)}" ${error && b.status === 'failed' ? `title="${esc(error)}"` : ''}>${esc(b.status)}</span>
                    ${progress}
                </td>
                <td>${b.fileCount || 0}${b.totalSize ? ` <small>(${(b.totalSize / 1048576).toFixed(1)} MB)</small>` : ''}</td>
                <td>${esc((b.buildId || '').substring(0, 8))}…</td>
                <td>
                    ${canEdit ? `<button class="btn btn-sm btn-primary" data-action="open-build-editor" data-id="${b.id}">Edit</button>` : ''}
                    ${canEdit ? `<button class="btn btn-sm" data-action="repack-build" data-id="${b.id}" title="Group small files into ZIP chunks for faster client downloads">Repack</button>` : ''}
                    <button class="btn btn-sm" data-action="view-build" data-build-id="${esc(b.buildId)}">Manifest</button>
                    <button class="btn btn-sm" data-action="view-logs" data-id="${b.id}" data-name="${esc(b.name)}">Logs</button>
                    ${canDelete ? `<button class="btn btn-sm btn-danger" data-action="delete-build" data-id="${b.id}">Delete</button>` : (busy ? '<small class="muted">in progress</small>' : '')}
                </td>
            </tr>`;
        }).join('');
    } catch (e) {
        if (!silent) {
            console.error(e);
            toast('error', 'Failed to load builds: ' + e.message);
        }
    }
}

function updateBuildsPager(data) {
    const info = document.getElementById('builds-page-info');
    const prev = document.getElementById('builds-prev');
    const next = document.getElementById('builds-next');
    if (!info || !prev || !next) return;

    const page = (data && data.page) || buildsPage;
    const totalPages = (data && data.totalPages) || 0;
    const totalCount = (data && data.totalCount) || 0;

    info.textContent = totalCount === 0
        ? 'No builds'
        : `Page ${page} / ${Math.max(totalPages, 1)} · ${totalCount} total`;

    prev.disabled = page <= 1;
    next.disabled = totalPages === 0 || page >= totalPages;
}

// Live download / install progress: percent bar + bytes + speed + current step/file.
function renderBuildProgress(b) {
    const pct = Math.max(0, Math.min(100, b.progressPercent));
    const speed = fmtSpeed(b.downloadSpeed);
    let meta = `${pct}% · ${fmtBytes(b.bytesDownloaded)} / ${fmtBytes(b.totalBytes)}`;
    if (speed) meta += ` · ${speed}`;
    if (b.downloadedFiles !== null && b.downloadedFiles !== undefined && b.totalFiles) {
        meta += ` · files ${b.downloadedFiles}/${b.totalFiles}`;
    }
    return `
        <div class="build-progress">
            <div class="progress-track"><div class="progress-fill" style="width:${pct}%"></div></div>
            <div class="progress-meta">${esc(meta)}${b.currentStep ? `<div>${esc(b.currentStep)}</div>` : ''}${b.currentFile ? `<div class="muted">${esc(b.currentFile)}</div>` : ''}</div>
        </div>`;
}

// Statuses change in the background, so the table refreshes itself while visible.
// 10s keeps the view fresh without crowding the 15 req/10s IP rate limit.
function startBuildsRefresh() {
    stopBuildsRefresh();
    buildsTimer = setInterval(() => {
        if (currentPage === 'builds' && !document.getElementById('modal').classList.contains('active')) {
            loadBuilds(true);
        }
    }, 10000);
}

function stopBuildsRefresh() {
    if (buildsTimer) {
        clearInterval(buildsTimer);
        buildsTimer = null;
    }
}

async function viewBuild(el) {
    const buildId = el && el.dataset ? el.dataset.buildId : '';
    if (!buildId) return;

    try {
        const manifest = await api(`/builds/${buildId}/manifest`);
        if (!manifest) {
            toast('info', 'Manifest is not available yet (build is not completed).');
            return;
        }
        showModal(`
            <h3>Build Manifest: ${esc(manifest.displayName)}</h3>
            <p><strong>Game Version:</strong> ${esc(manifest.gameVersion)}</p>
            <p><strong>Loader:</strong> ${esc(manifest.loaderType)} ${esc(manifest.loaderVersion || '')}</p>
            <p><strong>Files:</strong> ${(manifest.files || []).length}</p>
            <pre class="json-view">${esc(JSON.stringify(manifest, null, 2))}</pre>
            <div class="btn-group">
                <button class="btn" data-action="close-modal">Close</button>
            </div>
        `);
    } catch (e) {
        toast('error', e.message);
    }
}

async function repackBuild(id) {
    try {
        const result = await api(`/builds/${id}/repack`, { method: 'POST' });
        toast('success', result.message || 'Build repack queued.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function repackAllBuilds() {
    if (!confirm('Queue ZIP bundle repacking for every completed build? This runs in the background.')) return;
    try {
        const result = await api('/builds/repack-all', { method: 'POST' });
        toast('success', result.message || `Queued ${result.queued || 0} build(s).`);
    } catch (e) {
        toast('error', e.message);
    }
}

async function deleteBuild(id) {
    if (!confirm('Delete this build and all of its uploaded files?')) return;
    try {
        await api(`/builds/${id}`, { method: 'DELETE' });
        toast('success', 'Build deleted.');
        await loadBuilds(false, true);
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- build editor ----------

async function openBuildEditor(id) {
    try {
        const [data, presets, directory] = await Promise.all([
            api(`/admin/builds/${id}/editor`),
            api('/admin/presets').catch(() => []),
            api(`/admin/builds/${id}/files?path=`)
        ]);

        editorBuild = data;
        editorBuild.fileCount = directory.totalFileCount ?? data.fileCount;
        editorBuild.totalSize = directory.totalSize ?? data.totalSize;
        editorPresets = Array.isArray(presets) ? presets : [];
        editorCurrentPath = directory.path || '';
        editorBreadcrumbs = directory.breadcrumbs || [];
        editorDirectories = directory.directories || [];
        editorFiles = directory.files || [];
        editorSelectedPath = null;
        editorFileContent = null;
        editorDirty = false;
        editorTab = 'files';
        editorSearch = '';

        renderBuildEditor();
    } catch (e) {
        toast('error', e.message);
    }
}

function description(value) {
    return value === null || value === undefined ? '' : String(value);
}

function renderBuildEditor() {
    if (!editorBuild) return;
    closeEditorRowMenu();
    document.getElementById('modal-body').innerHTML = buildEditorShell();
    const modal = document.getElementById('modal');
    modal.classList.add('active', 'wide', 'editor');

    if (editorTab === 'files' && editorSelectedPath) {
        renderEditorFilePane();
    } else if (editorTab === 'manifest') {
        loadEditorManifest();
    }
}

function buildEditorShell() {
    const b = editorBuild;
    const tabs = [
        ['settings', 'Settings'],
        ['files', `Files <span class="muted">${editorBuild.fileCount || 0}</span>`],
        ['manifest', 'Manifest']
    ];

    return `
        <div class="editor-head">
            <div>
                <h3>${esc(b.name)} <span class="status status-${esc(b.status)}">${esc(b.status)}</span></h3>
                <p class="muted">${esc(b.mcVersion)} · ${esc(b.loaderType)}${b.loaderVersion ? ' ' + esc(b.loaderVersion) : ''} · build ${esc(description(b.buildKey).substring(0, 8))}…</p>
            </div>
            <button class="btn btn-sm" data-action="close-modal">Close</button>
        </div>
        <div class="editor-tabs">
            ${tabs.map(([id, label]) =>
                `<button class="editor-tab ${editorTab === id ? 'active' : ''}" data-action="editor-tab" data-tab="${id}">${label}</button>`
            ).join('')}
        </div>
        <div class="editor-body">
            ${editorTab === 'settings' ? buildSettingsTab()
                : editorTab === 'files' ? buildFilesTab()
                : buildManifestTab()}
        </div>`;
}

function buildSettingsTab() {
    const b = editorBuild;
    const mc = description(b.mcVersion).toLowerCase();
    const loader = description(b.loaderType).toLowerCase();
    const matchingPresets = (editorPresets || []).filter(p =>
        description(p.gameVersion).toLowerCase() === mc &&
        description(p.loaderType).toLowerCase() === loader);

    const presetOptions = ['<option value="">No preset</option>']
        .concat(matchingPresets.map(p =>
            `<option value="${p.id}" ${String(p.id) === String(b.buildPresetId) ? 'selected' : ''}>${esc(p.name)}</option>`))
        .join('');

    return `
        <div class="editor-settings">
            <h4>Build settings</h4>
            <div class="editor-form-grid">
                <label>Name
                    <input id="editor-name" type="text" maxlength="100" value="${esc(b.name)}">
                </label>
                <label>Status
                    <input type="text" value="${esc(b.status)}" disabled>
                </label>
                <label>Minecraft version
                    <input type="text" value="${esc(b.mcVersion)}" disabled>
                </label>
                <label>Loader
                    <input type="text" value="${esc(b.loaderType)}" disabled>
                </label>
                <label>Loader version
                    <input id="editor-loader-version" type="text" maxlength="100" value="${esc(b.loaderVersion || '')}">
                </label>
                <label>Preset
                    <select id="editor-preset">${presetOptions}</select>
                </label>
            </div>
            <p class="hint">Minecraft version and loader are fixed for an existing build. Saving updates the build row and the display name in the client manifest.</p>
            <div class="editor-actions">
                <button class="btn btn-primary" data-action="editor-save-settings">Save settings</button>
            </div>
        </div>`;
}

function buildFilesTab() {
    return editorSelectedPath ? buildFileEditorView() : buildDirectoryView();
}

function buildDirectoryView() {
    return `
        <div class="editor-directory-view">
            <div class="file-breadcrumbs" id="editor-breadcrumbs">
                ${buildBreadcrumbs()}
            </div>
            <div class="editor-toolbar file-toolbar">
                <input id="editor-file-search" type="text" placeholder="Filter this folder..." value="${esc(editorSearch)}">
                <button class="btn btn-sm" data-action="editor-new-directory">Create Directory</button>
                <button class="btn btn-sm btn-primary" data-action="editor-upload">Upload</button>
                <button class="btn btn-sm" data-action="editor-new-file">New File</button>
                <span class="file-drop-hint">or drop files here</span>
                <input type="file" id="editor-upload-input" multiple hidden>
            </div>
            <div id="editor-new-dir-row" class="editor-new-row" hidden>
                <input id="editor-new-dir-name" type="text" placeholder="folder name or nested/folder">
                <button class="btn btn-sm btn-primary" data-action="editor-create-directory">Create directory</button>
            </div>
            <div id="editor-new-file-row" class="editor-new-row" hidden>
                <input id="editor-new-file-name" type="text" placeholder="file.txt or nested/file.txt">
                <button class="btn btn-sm btn-primary" data-action="editor-create-file">Create file</button>
            </div>
            <div class="file-table-card">
                <table class="file-table">
                    <thead>
                        <tr>
                            <th>Name</th>
                            <th>Size</th>
                            <th>Policy</th>
                            <th>Modified</th>
                            <th></th>
                        </tr>
                    </thead>
                    <tbody id="editor-dir-rows">${buildDirectoryRows()}</tbody>
                </table>
            </div>
            <div id="editor-drop-overlay" class="editor-drop-overlay" hidden>
                <div class="editor-drop-card">
                    <strong>Drop files to upload</strong>
                    <span>into <span id="editor-drop-path">${esc(editorCurrentPath || '/')}</span></span>
                    <small>Multiple files are supported</small>
                </div>
            </div>
        </div>`;
}

function buildBreadcrumbs() {
    const crumbs = editorBreadcrumbs.length
        ? editorBreadcrumbs
        : [{ name: '/', path: '' }];

    return crumbs.map((crumb, index) => {
        const isLast = index === crumbs.length - 1;
        const label = isLast
            ? `<span class="crumb-current">${esc(crumb.name)}</span>`
            : `<button class="crumb-link" data-action="editor-dir" data-path="${esc(crumb.path)}">${esc(crumb.name)}</button>`;

        // The root crumb is already "/", so do not add another slash before the first segment.
        return `${index > 1 ? '<span class="crumb-sep">/</span>' : ''}${label}`;
    }).join('');
}

function buildDirectoryRows() {
    const term = (editorSearch || '').trim().toLowerCase();
    const directories = editorDirectories.filter(d => !term || d.name.toLowerCase().includes(term));
    const files = editorFiles.filter(f => !term || description(f.name).toLowerCase().includes(term));

    if (!directories.length && !files.length) {
        return `<tr><td colspan="5" class="file-empty">${term ? 'Nothing matches this filter.' : 'This folder is empty.'}</td></tr>`;
    }

    return directories.map(d => `
        <tr>
            <td class="file-name-cell">
                <div class="file-name-inner">
                    ${fileIcon(true)}
                    <button class="file-name-link" data-action="editor-dir" data-path="${esc(d.path)}">${esc(d.name)}</button>
                </div>
            </td>
            <td class="file-size-cell">—</td>
            <td class="file-policy-cell">—</td>
            <td class="file-modified-cell">${fmtTimestamp(d.modifiedAt)}</td>
            <td class="file-actions-cell">
                ${rowMenu('dir', d.path)}
            </td>
        </tr>`).join('') +
        files.map(f => `
        <tr>
            <td class="file-name-cell">
                <div class="file-name-inner">
                    ${fileIcon(false)}
                    <button class="file-name-link" data-action="editor-open-file" data-path="${esc(f.path)}">${esc(f.name)}</button>
                </div>
            </td>
            <td class="file-size-cell">${fmtBytes(f.size)}</td>
            <td class="file-policy-cell">
                <select class="file-policy-select" data-policy-path="${esc(f.path)}"
                        aria-label="Sync policy for ${esc(f.name)}">
                    ${filePolicyOptions(f.policy)}
                </select>
            </td>
            <td class="file-modified-cell">${fmtTimestamp(f.modifiedAt)}</td>
            <td class="file-actions-cell">
                ${rowMenu('file', f.path)}
            </td>
        </tr>`).join('');
}

function fileIcon(isDirectory) {
    return isDirectory
        ? '<svg class="file-ico folder" viewBox="0 0 24 24"><path d="M3 7a2 2 0 0 1 2-2h5l2 2h7a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg>'
        : '<svg class="file-ico" viewBox="0 0 24 24"><path d="M6 2h8l4 4v16H6z"/><path d="M14 2v5h5"/></svg>';
}

const BUILD_FILE_POLICIES = ['FORCE_SYNC', 'DOWNLOAD_ONCE', 'PRESERVE'];

function filePolicyOptions(current) {
    const normalized = description(current).trim().toUpperCase();
    return BUILD_FILE_POLICIES
        .map(value => `<option value="${value}" ${value === normalized ? 'selected' : ''}>${value}</option>`)
        .join('');
}

function rowMenu(kind, path) {
    return `<button class="row-menu-btn" data-action="editor-row-menu" data-kind="${kind}" data-path="${esc(path)}" aria-label="File actions">…</button>`;
}

function showEditorRowMenu(button) {
    closeEditorRowMenu();

    const kind = button.dataset.kind;
    const path = button.dataset.path;
    const items = kind === 'dir'
        ? [['editor-dir', 'Open', false], ['editor-delete-dir', 'Delete', true]]
        : [
            ['editor-open-file', 'Edit', false],
            ['editor-download', 'Download', false],
            ['editor-rename', 'Rename', false],
            ['editor-delete', 'Delete', true]
        ];

    const menu = document.createElement('div');
    menu.id = 'editor-row-menu';
    menu.className = 'row-menu-popup';
    menu.innerHTML = items.map(([action, label, danger]) =>
        `<button class="${danger ? 'danger' : ''}" data-action="${action}" data-path="${esc(path)}">${esc(label)}</button>`
    ).join('');

    document.body.appendChild(menu);

    const rect = button.getBoundingClientRect();
    const menuRect = menu.getBoundingClientRect();
    const top = Math.min(rect.bottom + 4, window.innerHeight - menuRect.height - 8);
    const left = Math.max(8, rect.right - menuRect.width);

    menu.style.top = `${Math.max(8, top)}px`;
    menu.style.left = `${left}px`;
}

function closeEditorRowMenu() {
    document.getElementById('editor-row-menu')?.remove();
}

function buildFileEditorView() {
    return `
        <div class="editor-file-view">
            <div class="editor-toolbar file-toolbar">
                <button class="btn btn-sm" data-action="editor-back">← Back</button>
                <span class="muted">${esc(editorCurrentPath || '/')}</span>
            </div>
            <section id="editor-file-pane" class="editor-file-pane"></section>
        </div>`;
}

function renderDirectoryRows() {
    const host = document.getElementById('editor-dir-rows');
    if (host) host.innerHTML = buildDirectoryRows();
}

function renderEditorFilePane() {
    const host = document.getElementById('editor-file-pane');
    if (!host) return;

    if (!editorSelectedPath) {
        host.innerHTML = '<div class="editor-empty">Select a file to view or edit it.</div>';
        return;
    }

    const file = editorFiles.find(f => f.path === editorSelectedPath);
    if (!file) {
        host.innerHTML = '<div class="editor-empty">This file is no longer in the build.</div>';
        return;
    }

    const path = esc(file.path);
    const head = `
        <h4>${esc(file.name || file.path)}</h4>
        <p class="muted">${fmtBytes(file.size)} · sha256 ${esc(description(file.sha256).substring(0, 12))}…</p>
        <div class="editor-policy-row">
            <span>Sync policy</span>
            <select class="file-policy-select" data-policy-path="${path}"
                    aria-label="Sync policy for ${esc(file.name || file.path)}">
                ${filePolicyOptions(file.policy)}
            </select>
        </div>
        <div class="editor-file-actions">
            <button class="btn btn-sm" data-action="editor-download" data-path="${path}">Download</button>
            <button class="btn btn-sm" data-action="editor-rename" data-path="${path}">Rename</button>
            <button class="btn btn-sm btn-danger" data-action="editor-delete" data-path="${path}">Delete</button>
        </div>`;

    if (!file.editable) {
        host.innerHTML = head +
            '<div class="editor-binary">This is a binary file. Download it, edit it locally, then upload the replacement.</div>';
        return;
    }

    if (!editorFileContent) {
        host.innerHTML = head + '<div class="editor-empty">Loading file…</div>';
        return;
    }

    if (editorFileContent.isBinary) {
        host.innerHTML = head +
            '<div class="editor-binary">The file is not valid UTF-8 text. Download it and edit it locally.</div>';
        return;
    }

    host.innerHTML = head + `
        <textarea id="editor-textarea" class="editor-textarea" spellcheck="false">${esc(editorFileContent.content)}</textarea>
        <div class="editor-actions">
            <button class="btn btn-primary" data-action="editor-save-file">Save file</button>
            <span id="editor-dirty" class="editor-dirty">${editorDirty ? 'Unsaved changes' : ''}</span>
        </div>`;
}

async function navigateEditorDirectory(path) {
    if (editorDirty && !confirm('Discard unsaved changes?')) return;
    await loadEditorDirectory(path);
}

async function loadEditorDirectory(path) {
    try {
        const dir = await api(
            `/admin/builds/${editorBuild.id}/files?path=${encodeURIComponent(path || '')}`);

        editorCurrentPath = dir.path || '';
        editorBreadcrumbs = dir.breadcrumbs || [];
        editorDirectories = dir.directories || [];
        editorFiles = dir.files || [];
        if (typeof dir.totalFileCount === 'number') editorBuild.fileCount = dir.totalFileCount;
        if (typeof dir.totalSize === 'number') editorBuild.totalSize = dir.totalSize;
        editorSelectedPath = null;
        editorFileContent = null;
        editorDirty = false;
        editorSearch = '';
        renderBuildEditor();
    } catch (e) {
        toast('error', e.message);
    }
}

async function selectEditorFile(path) {
    if (path === editorSelectedPath) return;
    if (editorDirty && !confirm('Discard unsaved changes?')) return;

    editorSelectedPath = path;
    editorDirty = false;
    editorFileContent = null;
    renderBuildEditor();

    const file = editorFiles.find(f => f.path === path);
    if (file && file.editable) {
        await loadEditorFileContent(path);
    }
}

async function loadEditorFileContent(path) {
    try {
        const content = await api(
            `/admin/builds/${editorBuild.id}/files/content?path=${encodeURIComponent(path)}`);
        if (editorSelectedPath !== path) return;
        editorFileContent = content;
        renderEditorFilePane();
    } catch (e) {
        if (editorSelectedPath === path) {
            editorFileContent = { isBinary: true, content: '' };
            renderEditorFilePane();
        }
        toast('error', e.message);
    }
}

async function saveEditorFile() {
    const area = document.getElementById('editor-textarea');
    if (!area || !editorSelectedPath) return;

    const button = document.querySelector('[data-action="editor-save-file"]');
    if (button) {
        button.disabled = true;
        button.textContent = 'Saving…';
    }

    try {
        const file = await api(`/admin/builds/${editorBuild.id}/files/content`, {
            method: 'PUT',
            body: JSON.stringify({ path: editorSelectedPath, content: area.value })
        });

        file.name = file.name || description(editorSelectedPath).split('/').pop();
        editorFileContent = {
            ...editorFileContent,
            content: area.value,
            size: file.size,
            sha256: file.sha256,
            policy: file.policy,
            isBinary: false
        };
        editorDirty = false;
        updateEditorFile(file);
        renderEditorFilePane();
        toast('success', 'File saved and the client manifest updated.');
    } catch (e) {
        toast('error', e.message);
        if (button) {
            button.disabled = false;
            button.textContent = 'Save file';
        }
    }
}

function updateEditorFile(file) {
    const index = editorFiles.findIndex(f => f.path === file.path);
    if (index >= 0) {
        editorFiles[index] = file;
    } else {
        editorFiles.push(file);
    }

    editorFiles.sort((a, b) => a.name.localeCompare(b.name));
}

async function updateEditorFilePolicy(path, policy, select) {
    if (!editorBuild || !path) return;

    const existing = editorFiles.find(f => f.path === path);
    const previous = existing?.policy || '';
    if (select) select.disabled = true;

    try {
        const file = await api(`/admin/builds/${editorBuild.id}/files/policy`, {
            method: 'PUT',
            body: JSON.stringify({ path, policy })
        });
        file.name = file.name || description(path).split('/').pop();
        updateEditorFile(file);
        if (select) select.disabled = false;

        if (editorSelectedPath === file.path) {
            if (editorFileContent) editorFileContent.policy = file.policy;
        } else {
            renderDirectoryRows();
        }

        toast('success', `${file.name || path}: policy changed to ${file.policy}.`);
    } catch (e) {
        if (select) {
            select.disabled = false;
            select.value = previous;
        }
        toast('error', e.message);
    }
}

async function deleteEditorFile(path = editorSelectedPath) {
    if (!path) return;
    if (!confirm(`Delete ${path}?`)) return;

    try {
        await api(`/admin/builds/${editorBuild.id}/files?path=${encodeURIComponent(path)}`, { method: 'DELETE' });
        editorSelectedPath = null;
        editorFileContent = null;
        editorDirty = false;
        await loadEditorDirectory(editorCurrentPath);
        toast('success', 'File deleted and the client manifest updated.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function renameEditorFile(path = editorSelectedPath) {
    if (!path) return;

    const from = path;
    const to = prompt('New path', from);
    if (!to || to === from) return;

    const wasEditing = Boolean(editorSelectedPath);

    try {
        const file = await api(`/admin/builds/${editorBuild.id}/files/rename`, {
            method: 'POST',
            body: JSON.stringify({ from, to })
        });

        const parent = file.path.includes('/')
            ? file.path.slice(0, file.path.lastIndexOf('/'))
            : '';

        await loadEditorDirectory(parent);
        if (wasEditing) await selectEditorFile(file.path);
        toast('success', 'File renamed and the client manifest updated.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function downloadEditorFile(path = editorSelectedPath) {
    if (!path) return;

    try {
        const res = await fetch(
            `${API_BASE}/admin/builds/${editorBuild.id}/files/download?path=${encodeURIComponent(path)}`,
            { headers: { 'Authorization': `Bearer ${token}` } });

        if (res.status === 401) {
            logout();
            throw new Error('Session expired, please sign in again');
        }

        if (!res.ok) {
            let message = `HTTP ${res.status}`;
            try {
                const body = await res.json();
                message = body.message || body.error || message;
            } catch (e) {
                // Keep the status fallback.
            }
            throw new Error(friendlyError(message));
        }

        const blob = await res.blob();
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = path.split('/').pop() || 'file';
        document.body.appendChild(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (e) {
        toast('error', e.message);
    }
}

let editorUploadInProgress = false;

function setEditorDropOverlay(visible) {
    const view = document.querySelector('.editor-directory-view');
    if (!view) return;

    const overlay = document.getElementById('editor-drop-overlay');
    if (!overlay) return;

    if (visible) {
        const path = document.getElementById('editor-drop-path');
        if (path) path.textContent = editorCurrentPath || '/';
    }

    overlay.hidden = !visible;
    view.classList.toggle('drop-active', visible);
}

function editorDropTarget(event) {
    return event.target instanceof Element
        ? event.target.closest('.editor-directory-view')
        : null;
}

function editorFileDropZone(event) {
    const zone = editorDropTarget(event);
    if (!zone || !editorBuild || editorSelectedPath) return null;

    const types = event.dataTransfer?.types;
    if (!types || !Array.from(types).includes('Files')) return null;

    return zone;
}

async function uploadEditorFiles(files) {
    if (!files || !files.length || !editorBuild) return;
    if (editorUploadInProgress) {
        const input = document.getElementById('editor-upload-input');
        if (input) input.value = '';
        toast('info', 'An upload is already in progress.');
        return;
    }

    const list = Array.from(files);
    const directory = editorCurrentPath;
    let uploaded = 0;

    editorUploadInProgress = true;
    try {
        toast('info', `Uploading ${list.length} file(s) to ${directory || '/'}...`);

        for (const file of list) {
            try {
                const target = directory
                    ? `${directory}/${file.name}`
                    : file.name;

                const fd = new FormData();
                fd.append('file', file);
                fd.append('path', target);

                await api(`/admin/builds/${editorBuild.id}/files`, { method: 'POST', body: fd });
                uploaded++;
            } catch (e) {
                toast('error', `${file.name}: ${e.message}`);
            }
        }
    } finally {
        editorUploadInProgress = false;
        const input = document.getElementById('editor-upload-input');
        if (input) input.value = '';
    }

    if (uploaded) {
        await loadEditorDirectory(editorCurrentPath);
        toast('success', `Uploaded ${uploaded} file(s).`);
    }
}

function createEditorFile() {
    const row = document.getElementById('editor-new-file-row');
    if (row) row.removeAttribute('hidden');
    document.getElementById('editor-new-file-name')?.focus();
}

async function createEditorFileConfirm() {
    const name = val('editor-new-file-name');
    if (!name) {
        toast('error', 'Enter a file name.');
        return;
    }

    const path = editorCurrentPath ? `${editorCurrentPath}/${name}` : name;

    try {
        const file = await api(`/admin/builds/${editorBuild.id}/files/content`, {
            method: 'PUT',
            body: JSON.stringify({ path, content: '' })
        });

        document.getElementById('editor-new-file-name').value = '';
        document.getElementById('editor-new-file-row')?.setAttribute('hidden', 'hidden');

        const parent = file.path.includes('/')
            ? file.path.slice(0, file.path.lastIndexOf('/'))
            : '';

        await loadEditorDirectory(parent);
        await selectEditorFile(file.path);
        toast('success', 'File created.');
    } catch (e) {
        toast('error', e.message);
    }
}

function createEditorDirectoryPrompt() {
    const row = document.getElementById('editor-new-dir-row');
    if (row) row.removeAttribute('hidden');
    document.getElementById('editor-new-dir-name')?.focus();
}

async function createEditorDirectory() {
    const name = val('editor-new-dir-name');
    if (!name) {
        toast('error', 'Enter a directory name.');
        return;
    }

    const path = editorCurrentPath ? `${editorCurrentPath}/${name}` : name;

    try {
        await api(`/admin/builds/${editorBuild.id}/directories`, {
            method: 'POST',
            body: JSON.stringify({ path })
        });

        document.getElementById('editor-new-dir-name').value = '';
        document.getElementById('editor-new-dir-row')?.setAttribute('hidden', 'hidden');
        await loadEditorDirectory(editorCurrentPath);
        toast('success', 'Directory created.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function deleteEditorDirectory(path) {
    if (!path) return;
    if (!confirm(`Delete directory ${path} and all files inside it?`)) return;

    try {
        await api(`/admin/builds/${editorBuild.id}/directories?path=${encodeURIComponent(path)}`, {
            method: 'DELETE'
        });
        await loadEditorDirectory(editorCurrentPath);
        toast('success', 'Directory deleted and the client manifest updated.');
    } catch (e) {
        toast('error', e.message);
    }
}
async function saveEditorSettings() {
    const name = val('editor-name');
    if (!name) {
        toast('error', 'Build name cannot be empty.');
        return;
    }

    const preset = val('editor-preset');
    const body = {
        name,
        loaderVersion: val('editor-loader-version') || null,
        buildPresetId: preset ? Number(preset) : null
    };

    try {
        const result = await api(`/admin/builds/${editorBuild.id}/settings`, {
            method: 'PUT',
            body: JSON.stringify(body)
        });

        editorBuild.name = result.name;
        editorBuild.loaderVersion = result.loaderVersion;
        editorBuild.buildPresetId = result.buildPresetId;
        renderBuildEditor();
        toast('success', 'Build settings saved.');
        loadBuilds(true);
    } catch (e) {
        toast('error', e.message);
    }
}

function switchEditorTab(tab) {
    if (tab === editorTab) return;
    if (editorDirty && !confirm('Discard unsaved changes?')) return;

    editorDirty = false;
    editorTab = tab;
    renderBuildEditor();
}

async function loadEditorManifest() {
    const host = document.getElementById('editor-manifest-view');
    if (!host) return;

    host.textContent = 'Loading…';
    try {
        const manifest = await api(`/admin/builds/${editorBuild.id}/manifest`);
        host.textContent = JSON.stringify(manifest, null, 2);
    } catch (e) {
        host.textContent = 'Failed to load manifest: ' + e.message;
    }
}

async function downloadEditorManifest() {
    try {
        const manifest = await api(`/admin/builds/${editorBuild.id}/manifest`);
        const blob = new Blob([JSON.stringify(manifest, null, 2)], { type: 'application/json' });
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = `${editorBuild.buildKey || 'build'}-manifest.json`;
        document.body.appendChild(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- build log viewer ----------

// Opens a modal that streams the build's processing log; new lines are polled every
// two seconds while the modal is open, so an in-flight build's log stays live.
function viewBuildLogs(el) {
    const id = el && el.dataset ? el.dataset.id : '';
    const name = el && el.dataset ? (el.dataset.name || '') : '';
    if (!id) return;

    stopBuildLogRefresh();
    showModal(`
        <h3>Build Logs: ${esc(name)}</h3>
        <div id="build-log-view" class="log-view"><div class="muted">Loading…</div></div>
        <div class="btn-group">
            <button class="btn" data-action="close-modal">Close</button>
        </div>
    `);

    let lastId = 0;
    let first = true;

    const tick = async () => {
        const modal = document.getElementById('modal');
        const view = document.getElementById('build-log-view');
        if (!modal || !modal.classList.contains('active') || !view) {
            stopBuildLogRefresh();
            return;
        }
        try {
            const data = await api(`/builds/${id}/logs?afterId=${lastId}`);
            const lines = (data && data.logs) || [];
            if (lines.length && first) {
                view.innerHTML = '';
                first = false;
            }
            if (lines.length) {
                lastId = data.latestId || lines[lines.length - 1].id;
                view.insertAdjacentHTML('beforeend', lines.map(l => {
                    // Log messages arrive with blank lines around some stages; collapsing them
                    // keeps the dialog compact without losing stack-trace line breaks.
                    const text = String(l.message || '')
                        .replace(/\r\n/g, '\n')
                        .replace(/\n{2,}/g, '\n')
                        .trim();
                    return `<div class="log-line log-${esc(l.level || 'info')}">
                        <span class="log-time">${fmtLogTime(l.createdAt)}</span>
                        <span>${esc(text)}</span>
                     </div>`;
                }).join(''));
                view.scrollTop = view.scrollHeight;
            } else if (first) {
                view.innerHTML = '<div class="muted">No log lines recorded yet.</div>';
                first = false;
            }
        } catch (e) {
            if (first) {
                view.innerHTML = `<div class="log-line log-error">Failed to load logs: ${esc(e.message)}</div>`;
                first = false;
            }
        }
    };

    tick();
    buildLogTimer = setInterval(tick, 2000);
}

function stopBuildLogRefresh() {
    if (buildLogTimer) {
        clearInterval(buildLogTimer);
        buildLogTimer = null;
    }
}

// ---------- users ----------

async function loadUsers() {
    try {
        let rows;
        if (userQuery) {
            const data = await api(`/admin/users/search?query=${encodeURIComponent(userQuery)}`);
            rows = data || [];
        } else {
            const data = await api('/admin/users?page=1&pageSize=50');
            rows = data.data || [];
        }

        const tbody = document.querySelector('#users-table tbody');

        if (!rows.length) {
            tbody.innerHTML = '<tr><td colspan="7">No users found.</td></tr>';
            return;
        }

        tbody.innerHTML = rows.map(u => {
            const banned = !!u.isBanned;
            const banTitle = banned
                ? `Ban reason: ${esc(u.banReason || 'no reason')}, ${fmtBanExpiry(u.banExpiresAt)}`
                : '';
            const roleClass = roleStatusClass(u.role);
            const targetIsAdmin = String(u.role || '').toLowerCase() === 'admin';
            const manageable = canManageRole(u.role);
            const actions = [];

            if (manageable) {
                if (can('users.ban')) {
                    actions.push(banned
                        ? `<button class="btn btn-sm" data-action="unban-user" data-id="${u.id}">Unban</button>`
                        : `<button class="btn btn-sm btn-danger" data-action="ban-user" data-id="${u.id}" data-username="${esc(u.username)}">Ban</button>`);
                }
                if (can('users.change_role')) {
                    actions.push(`<button class="btn btn-sm" data-action="change-role" data-id="${u.id}" data-role="${esc(u.role)}">Role</button>`);
                }
                if (can('users.change_password')) {
                    actions.push(`<button class="btn btn-sm" data-action="change-password" data-id="${u.id}" data-username="${esc(u.username)}">Password</button>`);
                }
            }
            if (isAdmin && !targetIsAdmin) {
                actions.push(`<button class="btn btn-sm btn-danger" data-action="delete-user" data-id="${u.id}" data-username="${esc(u.username)}">Delete</button>`);
            }

            return `
            <tr>
                <td>${u.id}</td>
                <td>${manageable
                    ? `<button type="button" class="user-link" data-action="view-user" data-id="${u.id}" title="View user statistics">${esc(u.username)}</button>`
                    : esc(u.username)}</td>
                <td>${u.uuid ? esc(String(u.uuid).substring(0, 8)) + '…' : '—'}</td>
                <td><span class="status ${roleClass}">${esc(u.role)}</span></td>
                <td>${banned
                    ? `<span class="status status-banned" title="${banTitle}">Banned</span>`
                    : '<span class="status status-active">OK</span>'}</td>
                <td>${u.lastLogin ? fmtDate(u.lastLogin) : 'Never'}</td>
                <td>${actions.length ? actions.join(' ') : '—'}</td>
            </tr>`;
        }).join('');
    } catch (e) {
        console.error(e);
        toast('error', 'Failed to load users: ' + e.message);
    }
}

// ---------- activity ----------

async function loadActivity(resetPage = false) {
    if (resetPage) activityPage = 1;

    try {
        const params = new URLSearchParams({
            page: String(activityPage),
            pageSize: String(activityPageSize),
            days: String(activityDays)
        });
        if (activityQuery) params.set('query', activityQuery);
        if (activityAction) params.set('action', activityAction);
        if (activityActor) params.set('actor', activityActor);

        const data = await api('/admin/activity?' + params.toString());
        activityTotalPages = (data && data.totalPages) || 0;

        // Deletions/retention may leave the current page empty; fall back to the last page.
        if (activityPage > 1 && activityTotalPages > 0 && activityPage > activityTotalPages) {
            activityPage = activityTotalPages;
            return loadActivity();
        }

        renderActivitySummary(data.summary || {});
        renderActivityFilters(data.filterOptions || {});
        updateActivityPager(data);
        renderActivityTable(data.items || []);
        renderActivityTop(data.summary || {});
    } catch (e) {
        console.error(e);
        toast('error', 'Failed to load activity: ' + e.message);
    }
}

function renderActivitySummary(summary) {
    const set = (id, value) => {
        const el = document.getElementById(id);
        if (el) el.textContent = String(value ?? 0);
    };

    set('activity-stat-total', summary.totalCount || 0);
    set('activity-stat-today', summary.todayCount || 0);
    set('activity-stat-week', summary.last7DaysCount || 0);
    set('activity-stat-actors', summary.uniqueActors || 0);
}

function renderActivityFilters(options) {
    const actionSelect = document.getElementById('activity-action-filter');
    const actorSelect = document.getElementById('activity-actor-filter');
    if (!actionSelect || !actorSelect) return;

    actionSelect.innerHTML = '<option value="">All actions</option>' + (options.actions || [])
        .map(action => `<option value="${esc(action)}" ${action === activityAction ? 'selected' : ''}>${esc(activityActionLabel(action))}</option>`)
        .join('');
    actionSelect.value = activityAction;

    actorSelect.innerHTML = '<option value="">All actors</option>' + (options.actors || [])
        .map(actor => `<option value="${esc(actor)}" ${actor === activityActor ? 'selected' : ''}>${esc(actor)}</option>`)
        .join('');
    actorSelect.value = activityActor;
}

function updateActivityPager(data) {
    const info = document.getElementById('activity-page-info');
    const prev = document.getElementById('activity-prev');
    const next = document.getElementById('activity-next');
    if (!info || !prev || !next) return;

    const page = (data && data.page) || activityPage;
    const totalPages = (data && data.totalPages) || 0;
    const totalCount = (data && data.totalCount) || 0;

    info.textContent = totalCount === 0
        ? 'No activity'
        : `Page ${page} / ${Math.max(totalPages, 1)} · ${totalCount} events`;

    prev.disabled = page <= 1;
    next.disabled = totalPages === 0 || page >= totalPages;
}

function activityTargetLabel(targetType) {
    const text = String(targetType || '').replace(/_/g, ' ').trim();
    return text ? text[0].toUpperCase() + text.slice(1) : '';
}

function renderActivityTable(items) {
    const tbody = document.querySelector('#activity-table tbody');
    if (!tbody) return;

    if (!items.length) {
        tbody.innerHTML = '<tr><td colspan="5">No activity matches these filters.</td></tr>';
        return;
    }

    tbody.innerHTML = items.map(item => {
        const target = item.targetType
            ? `${activityTargetLabel(item.targetType)}${item.targetId !== null && item.targetId !== undefined ? ` #${item.targetId}` : ''}`
            : '—';
        const details = item.details || '';

        return `
            <tr>
                <td class="activity-when">${fmtDate(item.createdAt)}</td>
                <td><span class="activity-actor">${esc(item.actor)}</span></td>
                <td>
                    <span class="activity-action ${activityActionClass(item.action)}" title="${esc(item.action)}">${esc(activityActionLabel(item.action))}</span>
                    <small class="activity-action-key">${esc(item.action)}</small>
                </td>
                <td class="activity-target">${esc(target)}</td>
                <td class="activity-details" title="${esc(details)}">${esc(truncateText(details, 160)) || '—'}</td>
            </tr>`;
    }).join('');
}

function renderActivityTop(summary) {
    const actionsHost = document.getElementById('activity-top-actions');
    const actorsHost = document.getElementById('activity-top-actors');
    if (!actionsHost || !actorsHost) return;

    const topActions = summary.topActions || [];
    const maxAction = Math.max(...topActions.map(x => Number(x.count) || 0), 1);

    actionsHost.innerHTML = topActions.length
        ? topActions.map(item => `
            <div class="activity-bar-row">
                <div class="activity-bar-head">
                    <span>${esc(activityActionLabel(item.name))}</span>
                    <strong>${Number(item.count) || 0}</strong>
                </div>
                <div class="activity-bar"><div class="activity-bar-fill" style="width:${Math.max(4, (Number(item.count) || 0) / maxAction * 100)}%"></div></div>
            </div>`).join('')
        : '<p class="muted">No activity.</p>';

    const topActors = summary.topActors || [];
    actorsHost.innerHTML = topActors.length
        ? topActors.map(item => `
            <div class="activity-actor-row">
                <span class="activity-actor">${esc(item.name)}</span>
                <strong>${Number(item.count) || 0}</strong>
            </div>`).join('')
        : '<p class="muted">No activity.</p>';
}

function clearActivityFilters() {
    activityQuery = '';
    activityAction = '';
    activityActor = '';
    activityDays = 0;
    activityPage = 1;

    const search = document.getElementById('activity-search');
    const range = document.getElementById('activity-range');
    const action = document.getElementById('activity-action-filter');
    const actor = document.getElementById('activity-actor-filter');
    if (search) search.value = '';
    if (range) range.value = '0';
    if (action) action.value = '';
    if (actor) actor.value = '';

    loadActivity(true);
}

// ---------- downloads ----------

const DOWNLOAD_PLATFORMS = [
    { value: 'windows', label: 'Windows' },
    { value: 'macos_arm64', label: 'macOS Apple Silicon (arm64)' },
    { value: 'macos_x64', label: 'macOS Intel (x64)' },
    { value: 'linux', label: 'Linux' },
    { value: 'manual', label: 'Clean build (manual)' }
];

const DOWNLOAD_VARIANTS = {
    windows: [
        { value: 'setup_exe', label: 'Setup.exe' },
        { value: 'setup_msi', label: 'Setup.msi' },
        { value: 'portable_zip', label: 'Portable.zip' }
    ],
    macos_arm64: [
        { value: 'pkg', label: '.pkg' },
        { value: 'portable_zip', label: 'portable.zip' }
    ],
    macos_x64: [
        { value: 'pkg', label: '.pkg' },
        { value: 'portable_zip', label: 'portable.zip' }
    ],
    linux: [{ value: 'appimage', label: '.AppImage' }],
    manual: [{ value: 'archive', label: 'Archive (.mrpack / .zip)' }]
};

let downloadsData = null;
let pendingDownloadUploadId = null;
let cleanBuildsData = [];

function downloadPlatformLabel(value) {
    const entry = DOWNLOAD_PLATFORMS.find(p => p.value === value);
    return entry ? entry.label : value;
}

function downloadVariantLabel(value) {
    for (const list of Object.values(DOWNLOAD_VARIANTS)) {
        const entry = list.find(v => v.value === value);
        if (entry) return entry.label;
    }
    return value;
}

function downloadVariantOptions(platform, selected) {
    const list = DOWNLOAD_VARIANTS[platform] || [];
    return list.map(v =>
        `<option value="${esc(v.value)}" ${v.value === selected ? 'selected' : ''}>${esc(v.label)}</option>`
    ).join('');
}

function populateDownloadVariants(platform, selected) {
    const select = document.getElementById('download-artifact-variant');
    if (!select) return;
    select.innerHTML = downloadVariantOptions(platform, selected);
}

function downloadStateLabel(enabled) {
    const state = document.getElementById('downloads-state');
    if (!state) return;
    state.textContent = enabled ? 'ON' : 'OFF';
    state.className = 'status ' + (enabled ? 'status-active' : 'status-inactive');
}

async function loadDownloads() {
    try {
        const data = await api('/admin/downloads');
        downloadsData = data || {};
        const enabled = !!downloadsData.enabled;
        const toggle = document.getElementById('downloads-enabled-toggle');
        if (toggle) toggle.checked = enabled;
        downloadStateLabel(enabled);

        const message = document.getElementById('downloads-disabled-message');
        if (message) message.value = downloadsData.disabledMessage || '';
        const cleanBuildsToggle = document.getElementById('downloads-clean-builds-toggle');
        if (cleanBuildsToggle) cleanBuildsToggle.checked = downloadsData.cleanBuildDownloadsEnabled !== false;

        renderDownloadsTable(downloadsData.artifacts || []);
    } catch (e) {
        toast('error', 'Failed to load downloads: ' + e.message);
    }
}

function renderDownloadsTable(items) {
    const tbody = document.querySelector('#downloads-table tbody');
    if (!tbody) return;

    if (!items.length) {
        tbody.innerHTML = '<tr><td colspan="8" class="muted">No download artifacts yet. Add an artifact or sync GitHub Releases.</td></tr>';
        return;
    }

    tbody.innerHTML = items.map(a => {
        const fileInfo = a.fileName
            ? `<div>${esc(a.fileName)}</div>` +
              `<small class="muted">${esc(fmtBytes(a.sizeBytes))}${a.sha256 ? ' · sha256 ' + esc(String(a.sha256).slice(0, 12)) + '…' : ''}</small>`
            : '<small class="muted">External URL</small>';
        const urlInfo = a.downloadUrl
            ? `<div class="download-url-cell" title="${esc(a.downloadUrl)}">${esc(truncateText(a.downloadUrl, 46))}</div>`
            : '';
        const actions = [];
        if (can('builds.upload')) {
            actions.push(`<button class="btn btn-sm" data-action="edit-download-artifact" data-id="${a.id}">Edit</button>`);
            actions.push(`<button class="btn btn-sm" data-action="upload-download-artifact" data-id="${a.id}">Upload</button>`);
            actions.push(`<button class="btn btn-sm btn-danger" data-action="delete-download-artifact" data-id="${a.id}">Delete</button>`);
        }
        return `<tr>
            <td>${esc(downloadPlatformLabel(a.platform))}</td>
            <td>${esc(downloadVariantLabel(a.variant))}</td>
            <td>${esc(a.title)}</td>
            <td>${esc(a.version)}</td>
            <td><span class="badge ${a.isEnabled ? 'badge-on' : 'badge-off'}">${a.isEnabled ? 'enabled' : 'disabled'}</span></td>
            <td>${fileInfo}${urlInfo}</td>
            <td>${esc(fmtTimestamp(a.updatedAt))}${a.updatedBy ? `<br><small class="muted">${esc(a.updatedBy)}</small>` : ''}</td>
            <td><div class="btn-group">${actions.join('')}</div></td>
        </tr>`;
    }).join('');
}

async function saveDownloadSettings() {
    const enabled = !!document.getElementById('downloads-enabled-toggle')?.checked;
    const message = document.getElementById('downloads-disabled-message')?.value?.trim() || '';
    const cleanBuildDownloadsEnabled = !!document.getElementById('downloads-clean-builds-toggle')?.checked;
    try {
        await api('/admin/downloads/settings', {
            method: 'PUT',
            body: JSON.stringify({ enabled, disabledMessage: message, cleanBuildDownloadsEnabled })
        });
        toast('success', 'Download settings saved.');
        await loadDownloads();
    } catch (e) {
        toast('error', e.message);
    }
}

function showDownloadArtifactModal(artifactId) {
    const existing = (downloadsData?.artifacts || []).find(a => a.id === Number(artifactId)) || null;
    const isEdit = !!existing;
    const platform = existing?.platform || 'windows';
    const variant = existing?.variant || (DOWNLOAD_VARIANTS[platform]?.[0]?.value || 'setup_exe');

    const platformOptions = DOWNLOAD_PLATFORMS.map(p =>
        `<option value="${esc(p.value)}" ${p.value === platform ? 'selected' : ''}>${esc(p.label)}</option>`
    ).join('');

    const fileInfo = isEdit && existing.fileName
        ? `<p class="hint">Uploaded file: <strong>${esc(existing.fileName)}</strong> (${esc(fmtBytes(existing.sizeBytes))})` +
          `${existing.sha256 ? ` · sha256 <code>${esc(existing.sha256)}</code>` : ''}${existing.s3Key ? `<br>S3 key: <code>${esc(existing.s3Key)}</code>` : ''}</p>`
        : '';

    showModal(`
        <h3>${isEdit ? 'Edit download artifact' : 'Add download artifact'}</h3>
        <div class="form-group">
            <label for="download-artifact-platform">Platform</label>
            <select id="download-artifact-platform" ${isEdit ? 'disabled' : ''}>${platformOptions}</select>
        </div>
        <div class="form-group">
            <label for="download-artifact-variant">Variant</label>
            <select id="download-artifact-variant" ${isEdit ? 'disabled' : ''}>${downloadVariantOptions(platform, variant)}</select>
        </div>
        <div class="form-group">
            <label for="download-artifact-title">Button title (max 80)</label>
            <input type="text" id="download-artifact-title" maxlength="80" value="${esc(existing?.title || '')}">
        </div>
        <div class="form-group">
            <label for="download-artifact-version">Version (max 64)</label>
            <input type="text" id="download-artifact-version" maxlength="64" value="${esc(existing?.version || '')}">
        </div>
        <div class="form-group">
            <label for="download-artifact-url">Download URL (https://)</label>
            <input type="text" id="download-artifact-url" maxlength="1000" value="${esc(existing?.downloadUrl || '')}">
        </div>
        <div class="form-group">
            <label for="download-artifact-mirror">Mirror URL (optional, https://)</label>
            <input type="text" id="download-artifact-mirror" maxlength="1000" value="${esc(existing?.mirrorUrl || '')}">
        </div>
        <div class="form-group">
            <label for="download-artifact-notes">Notes / platform instructions (optional)</label>
            <textarea id="download-artifact-notes" rows="3" maxlength="4000">${esc(existing?.notes || '')}</textarea>
        </div>
        <div class="form-group">
            <label for="download-artifact-sort">Sort order</label>
            <input type="number" id="download-artifact-sort" value="${existing?.sortOrder ?? 0}">
        </div>
        <div class="form-group check-row">
            <input type="checkbox" id="download-artifact-enabled" ${existing?.isEnabled ? 'checked' : ''}>
            <label class="inline" for="download-artifact-enabled">Enabled (shown in the bot when global switch is on)</label>
        </div>
        ${fileInfo}
        <div class="btn-group">
            <button class="btn btn-primary" data-action="save-download-artifact" data-id="${isEdit ? existing.id : ''}">${isEdit ? 'Save' : 'Create'}</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);
}

async function saveDownloadArtifact(id) {
    const payload = {
        platform: val('download-artifact-platform'),
        variant: val('download-artifact-variant'),
        title: val('download-artifact-title'),
        version: val('download-artifact-version'),
        downloadUrl: val('download-artifact-url'),
        mirrorUrl: val('download-artifact-mirror') || null,
        notes: val('download-artifact-notes') || null,
        sortOrder: Number(val('download-artifact-sort')) || 0,
        isEnabled: !!document.getElementById('download-artifact-enabled')?.checked
    };

    try {
        await api('/admin/downloads/artifacts', {
            method: 'PUT',
            body: JSON.stringify(payload)
        });
        closeModal();
        toast('success', id ? 'Artifact saved.' : 'Artifact created.');
        await loadDownloads();
    } catch (e) {
        toast('error', e.message);
    }
}

function triggerDownloadUpload(id) {
    pendingDownloadUploadId = Number(id);
    const input = document.getElementById('download-upload-input');
    if (!input) return;
    input.value = '';
    input.click();
}

async function uploadDownloadFile(file) {
    const id = pendingDownloadUploadId;
    pendingDownloadUploadId = null;
    if (!id || !file) return;

    const formData = new FormData();
    formData.append('file', file);

    try {
        toast('info', `Uploading ${file.name}…`);
        const result = await api(`/admin/downloads/artifacts/${id}/upload`, {
            method: 'POST',
            body: formData
        });
        toast('success', `Uploaded ${result.fileName || 'file'}.`);
        await loadDownloads();
    } catch (e) {
        toast('error', e.message);
    }
}

async function deleteDownloadArtifact(id) {
    if (!confirm('Delete this download artifact? An object uploaded to S3 is removed too.')) return;
    try {
        await api(`/admin/downloads/artifacts/${id}`, { method: 'DELETE' });
        toast('success', 'Artifact deleted.');
        await loadDownloads();
    } catch (e) {
        toast('error', e.message);
    }
}

async function syncDownloadsFromGitHub() {
    const includePrerelease = !!document.getElementById('downloads-include-prerelease')?.checked;
    try {
        const result = await api(`/admin/downloads/sync-github?includePrerelease=${includePrerelease ? 'true' : 'false'}`, {
            method: 'POST'
        });
        toast('success', `Synced ${result.tag}: ${result.created} created, ${result.updated} updated.`);
        await loadDownloads();
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- clean builds for third-party launchers ----------

function cleanArchiveStatusBadge(status) {
    switch (status) {
        case 'ready':
            return '<span class="status status-active">Ready</span>';
        case 'missing':
            return '<span class="status status-pending">Not generated</span>';
        case 'queued':
            return '<span class="status status-pending">Queued</span>';
        case 'generating':
            return '<span class="status status-pending">Generating…</span>';
        case 'failed':
            return '<span class="status status-failed">Failed</span>';
        case 'empty':
            return '<span class="status status-failed">Empty</span>';
        case 'no_build':
            return '<span class="status status-inactive">No build</span>';
        default:
            return `<span class="status status-inactive">${esc(status || 'unknown')}</span>`;
    }
}

function renderCleanBuildsTable(items, tbodySelector = '#clean-builds-table tbody') {
    const tbody = document.querySelector(tbodySelector);
    if (!tbody) return;

    if (!items.length) {
        tbody.innerHTML = '<tr><td colspan="7" class="muted">No active servers. Add or activate a server first.</td></tr>';
        return;
    }

    tbody.innerHTML = items.map(a => {
        const build = a.buildId
            ? `<div>${esc(a.buildName || 'Build')}</div><small class="muted" title="${esc(a.buildId)}">${esc(shortBuildId(a.buildId))}</small>`
            : '<span class="muted">—</span>';
        const game = `${esc(a.gameVersion)}<br><small class="muted">${esc(a.loaderType)}${a.loaderVersion ? ' ' + esc(a.loaderVersion) : ''}</small>`;

        const archiveLines = [cleanArchiveStatusBadge(a.status)];
        if (a.fileName) archiveLines.push(`<div>${esc(a.fileName)}</div>`);
        if (a.fileCount != null) {
            archiveLines.push(`<small class="muted">${a.fileCount} files${a.sizeBytes != null ? ' · ' + esc(fmtBytes(a.sizeBytes)) : ''}</small>`);
        }
        if (a.error) archiveLines.push(`<small class="muted">${esc(a.error)}</small>`);

        const sha = a.sha256
            ? `<code title="${esc(a.sha256)}">${esc(String(a.sha256).slice(0, 12))}…</code>`
            : '<span class="muted">—</span>';

        const actions = [];
        const distributed = a.distributionEnabled !== false;
        const distribution = distributed
            ? '<span class="status status-active">Enabled</span>'
            : '<span class="status status-inactive">Disabled</span>';
        actions.push(`<button class="btn btn-sm" data-action="edit-clean-archive-description" data-id="${a.serverId}">Description</button>`);
        actions.push(`<button class="btn btn-sm" data-action="toggle-clean-archive-distribution" data-id="${a.serverId}" data-enabled="${distributed ? 'false' : 'true'}">${distributed ? 'Disable' : 'Enable'}</button>`);
        if (a.status === 'ready' || a.status === 'missing' || a.status === 'failed') {
            const force = a.status === 'ready';
            actions.push(`<button class="btn btn-sm" data-action="generate-clean-archive" data-id="${a.serverId}" data-force="${force ? 'true' : 'false'}">${force ? 'Rebuild' : 'Generate'}</button>`);
        }
        if (a.status === 'ready' && a.downloadUrl) {
            actions.push(`<a class="btn btn-sm" href="${esc(a.downloadUrl)}" target="_blank" rel="noopener">Download</a>`);
        }
        if (a.downloadUrl) {
            actions.push(`<button class="btn btn-sm" data-action="copy-clean-archive-link" data-url="${esc(a.downloadUrl)}">Copy link</button>`);
        }

        return `<tr>
            <td>${a.serverId} · ${esc(a.serverName)}</td>
            <td>${game}</td>
            <td>${build}</td>
            <td>${archiveLines.join('')}</td>
            <td>${sha}</td>
            <td>${distribution}</td>
            <td><div class="btn-group">${actions.length ? actions.join('') : '—'}</div></td>
        </tr>`;
    }).join('');
}

let cleanBuildsPollTimer = null;

function scheduleCleanBuildsPoll() {
    if (cleanBuildsPollTimer) return;
    cleanBuildsPollTimer = setTimeout(async () => {
        cleanBuildsPollTimer = null;
        await loadCleanBuilds();
    }, 5000);
}

async function loadCleanBuilds() {
    try {
        const items = await api('/admin/clean-builds');
        cleanBuildsData = items || [];
        renderCleanBuildsTable(items || [], '#clean-builds-table tbody');
        renderCleanBuildsTable(items || [], '#downloads-clean-builds-table tbody');
        if ((items || []).some(a => a.status === 'queued' || a.status === 'generating')) {
            scheduleCleanBuildsPoll();
        }
    } catch (e) {
        for (const selector of ['#clean-builds-table tbody', '#downloads-clean-builds-table tbody']) {
            const tbody = document.querySelector(selector);
            if (tbody) {
                tbody.innerHTML = `<tr><td colspan="7" class="muted">Failed to load clean builds: ${esc(e.message)}</td></tr>`;
            }
        }
        toast('error', 'Failed to load clean builds: ' + e.message);
    }
}

function showCleanArchiveDescriptionModal(serverId) {
    const item = (cleanBuildsData || []).find(entry => Number(entry.serverId) === Number(serverId));
    if (!item) {
        toast('error', 'Clean build archive not found.');
        return;
    }
    const currentDescription = item.descriptionHtml || '';
    showModal(`
        <h3>Edit clean build description</h3>
        <p class="hint">
            ${esc(item.serverId)} · ${esc(item.serverName || '')}
            ${item.descriptionIsCustom ? '· custom description' : '· generated default template'}
        </p>
        <p class="hint">Shown in the bot before the download button. Telegram supports bold, italic, underline, strikethrough, links, code, quotes and lists.</p>
        <div class="rich-editor">
            <div class="rich-toolbar">
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="bold" title="Bold"><b>B</b></button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="italic" title="Italic"><i>I</i></button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="underline" title="Underline"><u>U</u></button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="strikeThrough" title="Strikethrough"><s>S</s></button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="createLink" title="Insert link">Link</button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="formatBlock" data-value="pre" title="Code block">Code</button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="formatBlock" data-value="blockquote" title="Quote">Quote</button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="insertUnorderedList" title="Bulleted list">• List</button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="insertOrderedList" title="Numbered list">1. List</button>
                <button type="button" class="btn btn-sm" data-action="rte-cmd" data-cmd="removeFormat" title="Clear formatting">Clear</button>
            </div>
            <div id="clean-description-editor" class="rich-editor-surface" contenteditable="true" spellcheck="false">${currentDescription}</div>
        </div>
        <div class="btn-group">
            <button class="btn btn-primary" data-action="save-clean-archive-description" data-id="${item.serverId}">Save description</button>
            <button class="btn" data-action="reset-clean-archive-description" data-id="${item.serverId}">Reset to default</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);
    document.querySelectorAll('#modal-body [data-action="rte-cmd"]').forEach(button => {
        button.addEventListener('mousedown', event => event.preventDefault());
    });
    const editor = document.getElementById('clean-description-editor');
    if (editor) editor.focus();
}

function applyCleanDescriptionCommand(command, value) {
    const editor = document.getElementById('clean-description-editor');
    if (!editor) return;
    editor.focus();
    if (command === 'createLink') {
        const url = window.prompt('Link URL (http:// or https://):', 'https://');
        if (!url) return;
        const trimmed = url.trim();
        if (!/^https?:\/\//i.test(trimmed)) {
            toast('error', 'Only http:// and https:// links are allowed.');
            return;
        }
        document.execCommand('createLink', false, trimmed);
        return;
    }
    if (command === 'formatBlock') {
        document.execCommand('formatBlock', false, value || 'div');
        return;
    }
    document.execCommand(command, false, value || null);
}

async function saveCleanArchiveDescription(serverId) {
    const editor = document.getElementById('clean-description-editor');
    if (!editor) return;
    const descriptionHtml = editor.innerHTML.trim();
    try {
        await api(`/admin/clean-builds/${serverId}/description`, {
            method: 'PUT',
            body: JSON.stringify({ descriptionHtml: descriptionHtml.length ? descriptionHtml : null })
        });
        closeModal();
        toast('success', 'Clean build description saved.');
        await loadCleanBuilds();
    } catch (e) {
        toast('error', 'Failed to save clean build description: ' + e.message);
    }
}

async function resetCleanArchiveDescription(serverId) {
    if (!window.confirm('Reset this server description to the generated default template?')) return;
    try {
        await api(`/admin/clean-builds/${serverId}/description`, {
            method: 'PUT',
            body: JSON.stringify({ descriptionHtml: null })
        });
        closeModal();
        toast('success', 'Clean build description reset to default.');
        await loadCleanBuilds();
    } catch (e) {
        toast('error', 'Failed to reset clean build description: ' + e.message);
    }
}

async function toggleCleanArchiveDistribution(serverId, enabled, button) {
    if (button) button.disabled = true;
    try {
        await api(`/admin/clean-builds/${serverId}/distribution`, {
            method: 'PUT',
            body: JSON.stringify({ enabled })
        });
        toast('success', enabled
            ? 'Clean archive is now available for distribution.'
            : 'Clean archive is hidden from distribution.');
        await loadCleanBuilds();
    } catch (e) {
        if (button) button.disabled = false;
        toast('error', 'Failed to update clean archive distribution: ' + e.message);
    }
}

async function generateCleanArchive(serverId, force) {
    const buttons = document.querySelectorAll(`[data-action="generate-clean-archive"][data-id="${serverId}"]`);
    buttons.forEach(button => {
        button.disabled = true;
        button.textContent = 'Working…';
    });

    try {
        const result = await api(`/admin/clean-builds/${serverId}/build${force ? '?force=true' : ''}`, {
            method: 'POST'
        });
        if (result && (result.status === 'queued' || result.status === 'generating')) {
            toast('success', 'Clean archive generation started. This page will refresh automatically.');
        } else {
            toast('success', `Clean archive ready: ${result.fileName || 'archive'}.`);
        }
        await loadCleanBuilds();
        scheduleCleanBuildsPoll();
    } catch (e) {
        toast('error', 'Failed to build clean archive: ' + e.message);
        await loadCleanBuilds();
    }
}

async function copyCleanArchiveLink(button) {
    const raw = button?.dataset?.url;
    if (!raw) return;

    const url = new URL(raw, window.location.origin).href;
    try {
        if (navigator.clipboard && window.isSecureContext) {
            await navigator.clipboard.writeText(url);
        } else {
            const area = document.createElement('textarea');
            area.value = url;
            area.setAttribute('readonly', '');
            area.style.position = 'fixed';
            area.style.opacity = '0';
            document.body.appendChild(area);
            area.select();
            const copied = document.execCommand('copy');
            area.remove();
            if (!copied) throw new Error('clipboard is unavailable');
        }
        toast('success', 'Clean build download link copied.');
    } catch (e) {
        toast('error', 'Could not copy link: ' + e.message);
    }
}

// ---------- settings ----------

async function loadSettings() {
    if (!isAdmin) return;

    await loadTimeZoneSettings();
    await loadCaptchaSettings();

    try {
        const data = await api('/admin/status/maintenance');
        document.getElementById('maintenance-toggle').checked = !!data.isMaintenance;
        document.getElementById('maintenance-state').textContent = data.isMaintenance ? 'ON' : 'OFF';
    } catch (e) {
        console.error(e);
    }

    await loadRolePermissions();
    await loadTelegramCommandAccess();
}

async function loadTimeZoneSettings() {
    const select = document.getElementById('timezone-select');

    try {
        const data = await api('/admin/settings/timezone');
        currentTimeZone = data.timeZone || currentTimeZone;
        if (!select) return;

        const options = data.options || [];
        select.innerHTML = options.map(option =>
            `<option value="${esc(option.id)}">${esc(option.label)}</option>`).join('');
        if (!options.some(option => option.id === currentTimeZone)) {
            select.insertAdjacentHTML('afterbegin',
                `<option value="${esc(currentTimeZone)}">${esc(currentTimeZone)}</option>`);
        }
        select.value = currentTimeZone;
    } catch (e) {
        console.error(e);
        if (select) {
            select.innerHTML = `<option value="${esc(currentTimeZone)}">${esc(currentTimeZone)}</option>`;
        }
    }
}

async function saveTimeZone() {
    const select = document.getElementById('timezone-select');
    const timeZone = select ? String(select.value || '').trim() : '';
    if (!timeZone) {
        toast('error', 'Choose a time zone first.');
        return;
    }

    try {
        const data = await api('/admin/settings/timezone', {
            method: 'PUT',
            body: JSON.stringify({ timeZone })
        });
        currentTimeZone = data.timeZone || timeZone;
        toast('success', `Time zone saved: ${currentTimeZone}`);
        await loadPage(currentPage);
    } catch (e) {
        toast('error', e.message);
    }
}

function captchaStateLabel(enabled) {
    const state = document.getElementById('captcha-state');
    if (!state) return;
    state.textContent = enabled ? 'ON' : 'OFF';
    state.className = 'status ' + (enabled ? 'status-active' : 'status-inactive');
}

async function loadCaptchaSettings() {
    try {
        const data = await api('/admin/captcha/settings');
        captchaSettings = data || {};
        const enabled = !!captchaSettings.enabled;
        const toggle = document.getElementById('captcha-enabled-toggle');
        if (toggle) toggle.checked = enabled;
        captchaStateLabel(enabled);
        const chats = document.getElementById('captcha-protected-chats');
        if (chats) chats.value = (captchaSettings.protectedChatIds || []).join('\n');
        const timeout = document.getElementById('captcha-timeout');
        if (timeout) timeout.value = captchaSettings.timeoutSec ?? 180;
        const attempts = document.getElementById('captcha-max-attempts');
        if (attempts) attempts.value = captchaSettings.maxAttempts ?? 2;
        const options = document.getElementById('captcha-options-count');
        if (options) options.value = captchaSettings.optionsCount ?? 6;
    } catch (e) {
        toast('error', 'Failed to load captcha settings: ' + e.message);
    }
}

function parseCaptchaChatIds(value) {
    const text = String(value || '').trim();
    if (!text) return [];
    const ids = [];
    const seen = new Set();
    for (const part of text.split(/[\s,;]+/)) {
        const token = part.trim();
        if (!token) continue;
        if (!/^-?\d+$/.test(token)) {
            throw new Error('Protected chat IDs must be integers.');
        }
        const id = Number(token);
        if (!Number.isSafeInteger(id) || id === 0) {
            throw new Error(`Invalid protected chat ID: ${token}`);
        }
        if (!seen.has(id)) {
            seen.add(id);
            ids.push(id);
        }
    }
    return ids;
}

async function saveCaptchaSettings() {
    let protectedChatIds;
    try {
        protectedChatIds = parseCaptchaChatIds(document.getElementById('captcha-protected-chats')?.value || '');
    } catch (e) {
        toast('error', e.message);
        return;
    }
    const enabled = !!document.getElementById('captcha-enabled-toggle')?.checked;
    const timeoutSec = Number(document.getElementById('captcha-timeout')?.value);
    const maxAttempts = Number(document.getElementById('captcha-max-attempts')?.value);
    const optionsCount = Number(document.getElementById('captcha-options-count')?.value);
    if (enabled && protectedChatIds.length === 0) {
        toast('error', 'Add at least one protected chat ID before enabling captcha.');
        return;
    }
    try {
        const data = await api('/admin/captcha/settings', {
            method: 'PUT',
            body: JSON.stringify({ enabled, protectedChatIds, timeoutSec, maxAttempts, optionsCount })
        });
        captchaSettings = data || {};
        captchaStateLabel(!!captchaSettings.enabled);
        toast('success', 'Captcha settings saved.');
        await loadCaptchaSettings();
    } catch (e) {
        toast('error', e.message);
    }
}

async function loadPublicTimeZone() {
    try {
        const data = await api('/timezone');
        if (data && data.timeZone) currentTimeZone = data.timeZone;
    } catch (e) {
        console.warn('Failed to load time zone:', e);
    }
}

async function loadRolePermissions() {
    const host = document.getElementById('role-permissions');
    if (!host) return;

    try {
        const data = await api('/admin/permissions');
        const catalog = data.permissions || [];
        const roles = data.roles || [];

        host.innerHTML = roles.map(role => {
            const granted = new Set(role.permissions || []);
            const checks = catalog.map(permission => `
                <label class="perm-check">
                    <input type="checkbox" data-perm="${esc(permission.key)}" ${granted.has(permission.key) ? 'checked' : ''}>
                    <span>
                        <strong>${esc(permission.label)}</strong>
                        <small>${esc(permission.description)}</small>
                    </span>
                </label>`).join('');

            return `
                <div class="role-card" data-role="${esc(role.role)}">
                    <div class="role-card-head">
                        <h4>${esc(role.label)}</h4>
                        <span class="status ${roleStatusClass(role.role)}">${esc(role.role)}</span>
                    </div>
                    <div class="role-permissions">${checks}</div>
                    <button class="btn btn-primary" data-action="save-role-permissions" data-role="${esc(role.role)}">Save ${esc(role.label)} access</button>
                </div>`;
        }).join('');
    } catch (e) {
        console.error(e);
        host.innerHTML = `<p class="hint">Failed to load role permissions: ${esc(e.message)}</p>`;
    }
}

async function saveRolePermissions(role) {
    const card = document.querySelector(`.role-card[data-role="${CSS.escape(role)}"]`);
    if (!card) return;

    const permissions = Array.from(card.querySelectorAll('input[data-perm]:checked'))
        .map(input => input.dataset.perm);

    try {
        await api(`/admin/permissions/${encodeURIComponent(role)}`, {
            method: 'PUT',
            body: JSON.stringify({ permissions })
        });
        toast('success', `${role} access saved.`);
    } catch (e) {
        toast('error', e.message);
    }
}

async function loadTelegramCommandAccess() {
    const host = document.getElementById('telegram-command-access');
    if (!host) return;

    try {
        const data = await api('/admin/telegram/commands');
        const catalog = data.commands || [];
        const roles = data.roles || [];

        host.innerHTML = roles.map(role => {
            const disabled = new Set(role.disabledCommands || []);
            const checks = catalog.map(command => `
                <label class="perm-check">
                    <input type="checkbox" data-bot-command="${esc(command.key)}" ${disabled.has(command.key) ? '' : 'checked'}>
                    <span>
                        <strong>${esc(command.command)} — ${esc(command.label)}</strong>
                        <small>${esc(command.description)}</small>
                    </span>
                </label>`).join('');

            return `
                <div class="role-card" data-bot-role="${esc(role.role)}">
                    <div class="role-card-head">
                        <h4>${esc(role.label)}</h4>
                        <span class="status ${roleStatusClass(role.role)}">${esc(role.role)}</span>
                    </div>
                    <div class="role-permissions">${checks}</div>
                    <button class="btn btn-primary" data-action="save-telegram-command-access" data-role="${esc(role.role)}">Save ${esc(role.label)} commands</button>
                </div>`;
        }).join('');
    } catch (e) {
        console.error(e);
        host.innerHTML = `<p class="hint">Failed to load bot command access: ${esc(e.message)}</p>`;
    }
}

async function saveTelegramCommandAccess(role) {
    const card = document.querySelector(`.role-card[data-bot-role="${CSS.escape(role)}"]`);
    if (!card) return;

    const disabledCommands = Array.from(card.querySelectorAll('input[data-bot-command]:not(:checked)'))
        .map(input => input.dataset.botCommand);

    try {
        await api(`/admin/telegram/commands/${encodeURIComponent(role)}`, {
            method: 'PUT',
            body: JSON.stringify({ disabledCommands })
        });
        toast('success', `${role} bot commands saved.`);
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- crash reports ----------

function reportStatusBadge(status) {
    const value = String(status || 'new').toLowerCase();
    const cls = value === 'resolved'
        ? 'status-completed'
        : value === 'investigating'
            ? 'status-hashing'
            : 'status-pending';
    return `<span class="status ${cls}">${esc(value)}</span>`;
}

// ---------- game chat ----------

function startChatRefresh() {
    stopChatRefresh();
    if (!chatLive) return;

    chatTimer = setInterval(() => {
        if (currentPage === 'chat' &&
            chatPage === 1 &&
            !document.getElementById('modal').classList.contains('active')) {
            loadChat(false, true);
        }
    }, 5000);
}

function stopChatRefresh() {
    if (chatTimer) {
        clearInterval(chatTimer);
        chatTimer = null;
    }
}

async function loadChatServers(force = false) {
    if (chatServersLoaded && !force) return;

    try {
        const servers = await api('/admin/servers');
        const select = document.getElementById('chat-server-filter');
        if (!select) return;

        select.innerHTML = '<option value="">All servers</option>' +
            (servers || []).map(s =>
                `<option value="${s.id}">${esc(s.serverName)}</option>`
            ).join('');
        select.value = chatServerId;
        chatServersLoaded = true;
    } catch (e) {
        // The chat table will surface the API error; keep the filter usable.
    }
}

async function loadChat(resetPage = false, silent = false) {
    if (resetPage) chatPage = 1;

    const params = new URLSearchParams({
        page: String(chatPage),
        pageSize: String(chatPageSize)
    });
    if (chatServerId) params.set('serverId', chatServerId);
    if (chatQuery) params.set('query', chatQuery);

    try {
        const page = await api(`/admin/chat?${params.toString()}`);
        renderChat(page || {});
    } catch (e) {
        if (!silent) toast('error', 'Failed to load chat: ' + e.message);
    }
}

function renderChat(page) {
    const tbody = document.querySelector('#chat-table tbody');
    if (!tbody) return;

    const items = page.items || [];
    chatTotalPages = page.totalPages || 0;
    chatPage = page.page || 1;

    if (!items.length) {
        tbody.innerHTML = '<tr><td colspan="4" class="muted">No chat messages yet.</td></tr>';
    } else {
        tbody.innerHTML = items.map(m => {
            const player = `<div>${esc(m.playerName)}</div>` +
                (m.playerUuid ? `<small class="muted">${esc(m.playerUuid)}</small>` : '');
            const server = m.serverName || `#${m.serverId}`;
            return `<tr>
                <td class="chat-time">${esc(fmtMillis(m.sentAt))}</td>
                <td>${esc(server)}</td>
                <td class="chat-player">${player}</td>
                <td><div class="chat-message">${esc(m.message)}</div></td>
            </tr>`;
        }).join('');
    }

    const info = document.getElementById('chat-page-info');
    if (info) {
        info.textContent = chatTotalPages > 0
            ? `Page ${chatPage} / ${chatTotalPages}`
            : 'Page 1';
    }

    const prev = document.getElementById('chat-prev');
    const next = document.getElementById('chat-next');
    if (prev) prev.disabled = chatPage <= 1;
    if (next) next.disabled = chatTotalPages === 0 || chatPage >= chatTotalPages;
}

// ---------- player stats ----------

async function loadPlayerStatsServers(force = false) {
    if (playerStatsServersLoaded && !force) return;

    try {
        const servers = await api('/admin/servers');
        const select = document.getElementById('player-stats-server-filter');
        if (!select) return;

        select.innerHTML = '<option value="">All servers</option>' +
            (servers || []).map(s =>
                `<option value="${s.id}">${esc(s.serverName)}</option>`
            ).join('');
        select.value = playerStatsServerId;
        playerStatsServersLoaded = true;
    } catch (e) {
        // The stats table will surface the API error; keep the filter usable.
    }
}

async function loadPlayerStats(resetPage = false, silent = false) {
    if (resetPage) playerStatsPage = 1;

    const params = new URLSearchParams({
        page: String(playerStatsPage),
        pageSize: String(playerStatsPageSize)
    });
    if (playerStatsServerId) params.set('serverId', playerStatsServerId);
    if (playerStatsQuery) params.set('query', playerStatsQuery);

    try {
        const page = await api(`/admin/player-stats?${params.toString()}`);
        renderPlayerStats(page || {});
    } catch (e) {
        if (!silent) toast('error', 'Failed to load player stats: ' + e.message);
    }
}

function renderPlayerStats(page) {
    const tbody = document.querySelector('#player-stats-table tbody');
    if (!tbody) return;

    const items = page.items || [];
    playerStatsTotalPages = page.totalPages || 0;
    playerStatsPage = page.page || 1;

    if (!items.length) {
        tbody.innerHTML = '<tr><td colspan="5" class="muted">No player statistics yet.</td></tr>';
    } else {
        tbody.innerHTML = items.map(s => {
            const player = `<div>${esc(s.playerName)}</div>` +
                (s.playerUuid ? `<small class="muted">${esc(s.playerUuid)}</small>` : '');
            const server = s.serverName || `#${s.serverId}`;
            const stat = `<div>${esc(s.statId)}</div>` +
                `<small class="muted">${esc(s.statType)}</small>`;
            return `<tr>
                <td class="chat-time">${esc(fmtMillis(s.updatedAt))}</td>
                <td>${esc(server)}</td>
                <td class="chat-player">${player}</td>
                <td>${stat}</td>
                <td>${esc(Number(s.total).toLocaleString())}</td>
            </tr>`;
        }).join('');
    }

    const info = document.getElementById('player-stats-page-info');
    if (info) {
        info.textContent = playerStatsTotalPages > 0
            ? `Page ${playerStatsPage} / ${playerStatsTotalPages}`
            : 'Page 1';
    }

    const prev = document.getElementById('player-stats-prev');
    const next = document.getElementById('player-stats-next');
    if (prev) prev.disabled = playerStatsPage <= 1;
    if (next) next.disabled = playerStatsTotalPages === 0 || playerStatsPage >= playerStatsTotalPages;
}

async function loadReports(resetPage = false) {
    if (resetPage) reportsPage = 1;

    const params = new URLSearchParams({
        page: String(reportsPage),
        pageSize: String(reportsPageSize)
    });
    if (reportsStatus) params.set('status', reportsStatus);
    if (reportsKind) params.set('kind', reportsKind);
    if (reportsQuery) params.set('query', reportsQuery);

    try {
        const [page, stats] = await Promise.all([
            api(`/admin/reports?${params.toString()}`),
            api('/admin/reports/stats')
        ]);
        renderReports(page || {});
        renderReportStats(stats || {});
    } catch (e) {
        toast('error', e.message);
    }
}

function renderReportStats(stats) {
    const set = (id, value) => {
        const el = document.getElementById(id);
        if (el) el.textContent = value ?? 0;
    };
    set('reports-stat-new', stats.new);
    set('reports-stat-investigating', stats.investigating);
    set('reports-stat-resolved', stats.resolved);
    set('reports-stat-24h', stats.last24h);
}

function renderReports(page) {
    const tbody = document.querySelector('#reports-table tbody');
    if (!tbody) return;

    const items = page.items || [];
    reportsTotalPages = page.totalPages || 0;
    reportsPage = page.page || 1;

    if (items.length === 0) {
        tbody.innerHTML = '<tr><td colspan="7" class="muted">No crash reports yet.</td></tr>';
    } else {
        tbody.innerHTML = items.map(r => {
            const player = r.username
                ? `@${esc(r.username)}`
                : '<span class="muted">anonymous</span>';
            const device = r.deviceId
                ? `<br><small class="muted">${esc(String(r.deviceId).slice(0, 16))}…</small>`
                : '';
            const deleteBtn = can('reports.manage')
                ? `<button class="btn btn-sm btn-danger" data-action="delete-report" data-id="${r.id}">Delete</button>`
                : '';

            return `<tr>
                <td>${fmtDate(r.createdAt)}</td>
                <td>${player}${device}</td>
                <td><span class="badge ${r.kind === 'minecraft' ? 'badge-on' : 'badge-off'}">${esc(r.kind)}</span></td>
                <td>${esc(r.title)}</td>
                <td>${r.fileCount} · ${fmtBytes(r.totalBytes)}</td>
                <td>${reportStatusBadge(r.status)}</td>
                <td>
                    <button class="btn btn-sm" data-action="view-report" data-id="${r.id}">View</button>
                    ${deleteBtn}
                </td>
            </tr>`;
        }).join('');
    }

    const info = document.getElementById('reports-page-info');
    if (info) {
        info.textContent = reportsTotalPages > 0
            ? `Page ${reportsPage} / ${reportsTotalPages}`
            : 'Page 1';
    }

    const prev = document.getElementById('reports-prev');
    const next = document.getElementById('reports-next');
    if (prev) prev.disabled = reportsPage <= 1;
    if (next) next.disabled = reportsTotalPages === 0 || reportsPage >= reportsTotalPages;
}

async function viewReport(id) {
    try {
        const report = await api(`/admin/reports/${id}`);
        const manage = can('reports.manage');

        const files = (report.files || []).map(f => `
            <tr>
                <td>${esc(f.kind)}</td>
                <td>${esc(f.fileName)}</td>
                <td>${fmtBytes(f.size)}</td>
                <td>
                    <button class="btn btn-sm" data-action="view-report-file"
                            data-report="${report.id}" data-file="${f.id}">View</button>
                    <button class="btn btn-sm" data-action="download-report-file"
                            data-report="${report.id}" data-file="${f.id}">Download</button>
                </td>
            </tr>`).join('');

        const statusOptions = ['new', 'investigating', 'resolved']
            .map(s => `<option value="${s}" ${s === report.status ? 'selected' : ''}>${s}</option>`)
            .join('');

        showModal(`
            <h3>Report #${report.id} · ${esc(report.title)}</h3>
            <p class="hint">
                ${report.username ? `Player @${esc(report.username)}` : 'Anonymous report'}
                · ${esc(report.kind)} · ${fmtDate(report.createdAt)}
                ${report.serverName ? ` · server ${esc(report.serverName)}` : ''}
                · ${report.telegramLinked
                    ? '<span class="status status-active">Telegram linked</span>'
                    : '<span class="status status-inactive">Telegram not linked</span>'}
            </p>

            <div class="report-meta">
                <div><span>Status</span><strong>${reportStatusBadge(report.status)}</strong></div>
                <div><span>Launcher</span><strong>${esc(report.launcherVersion || '—')}</strong></div>
                <div><span>Minecraft</span><strong>${esc(report.minecraftVersion || '—')}</strong></div>
                <div><span>Loader</span><strong>${esc(report.loader || '—')}</strong></div>
                <div><span>Device</span><strong>${esc(report.deviceId || '—')}</strong></div>
                <div><span>OS</span><strong>${esc(report.os || '—')}</strong></div>
                <div><span>IP</span><strong>${esc(report.ip || '—')}</strong></div>
                <div><span>Consent</span><strong>v${esc(report.consentVersion)}</strong></div>
            </div>

            ${report.summary
                ? `<h4>Summary</h4><pre class="json-view">${esc(report.summary)}</pre>`
                : ''}

            <h4>Files</h4>
            ${files
                ? `<table class="report-files">
                       <thead><tr><th>Kind</th><th>Name</th><th>Size</th><th></th></tr></thead>
                       <tbody>${files}</tbody>
                   </table>`
                : '<p class="muted">No files.</p>'}

            ${manage ? `
                <h4>Support workflow</h4>
                <p class="hint">
                    ${report.telegramLinked
                        ? 'Saving a reply or changing the status sends a Telegram notification to the player.'
                        : 'The player has no linked Telegram account — replies and status changes cannot be delivered through the bot.'}
                </p>
                <div class="form-group">
                    <label>Status</label>
                    <select id="report-status">${statusOptions}</select>
                </div>
                <div class="form-group">
                    <label for="report-reply">Reply to player</label>
                    <textarea id="report-reply" rows="5" maxlength="2000"
                              placeholder="Explain the cause and the solution. This text is sent to the player via the Telegram bot.">${esc(report.adminReply || '')}</textarea>
                </div>
                <div class="form-group">
                    <label for="report-note">Internal admin note</label>
                    <textarea id="report-note" rows="4" maxlength="4000"
                              placeholder="Internal note for the team (not sent to the player)...">${esc(report.adminNote || '')}</textarea>
                </div>
                <div class="btn-group">
                    <button class="btn btn-primary" data-action="save-report" data-id="${report.id}">Save</button>
                </div>
            ` : ''}

            ${report.adminReplyAt
                ? `<p class="hint">Player reply saved ${fmtDate(report.adminReplyAt)} by ${esc(report.adminReplyBy || '—')}</p>`
                : ''}
            ${report.resolvedAt
                ? `<p class="hint">Resolved ${fmtDate(report.resolvedAt)} by ${esc(report.resolvedBy || '—')}</p>`
                : ''}
        `);
    } catch (e) {
        toast('error', e.message);
    }
}

async function saveReport(id) {
    const status = document.getElementById('report-status')?.value || null;
    const note = document.getElementById('report-note')?.value ?? null;
    const reply = document.getElementById('report-reply')?.value ?? null;

    try {
        const result = await api(`/admin/reports/${id}`, {
            method: 'PATCH',
            body: JSON.stringify({ status, adminNote: note, adminReply: reply })
        });
        if (result?.notificationQueued === true) {
            toast('success', 'Report updated. Player notified via Telegram.');
        } else if (result?.notificationQueued === false) {
            const reason = String(result.notificationReason || '');
            const detail = reason === 'anonymous' || reason === 'telegram_not_linked'
                ? 'the player has no linked Telegram account'
                : reason === 'bot_blocked'
                    ? 'the player blocked the bot'
                    : reason === 'telegram_disabled'
                        ? 'Telegram notifications are disabled'
                        : 'the notification could not be queued';
            toast('info', `Report updated; ${detail}.`);
        } else {
            toast('success', 'Report updated');
        }
        closeModal();
        await loadReports();
    } catch (e) {
        toast('error', e.message);
    }
}

async function deleteReport(id) {
    if (!confirm(`Delete report #${id}? This cannot be undone.`)) return;

    try {
        await api(`/admin/reports/${id}`, { method: 'DELETE' });
        toast('success', 'Report deleted');
        await loadReports();
    } catch (e) {
        toast('error', e.message);
    }
}

async function downloadReportFile(el) {
    const reportId = el?.dataset?.report;
    const fileId = el?.dataset?.file;
    if (!reportId || !fileId) return;

    try {
        const blob = await apiBlob(`/admin/reports/${reportId}/files/${fileId}`);
        const url = URL.createObjectURL(blob);

        const a = document.createElement('a');
        a.href = url;
        a.download = `report-${reportId}-${fileId}.log`;
        document.body.appendChild(a);
        a.click();
        a.remove();

        setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (e) {
        toast('error', e.message);
    }
}

async function viewReportFile(el) {
    const reportId = el?.dataset?.report;
    const fileId = el?.dataset?.file;
    if (!reportId || !fileId) return;

    try {
        const blob = await apiBlob(`/admin/reports/${reportId}/files/${fileId}`);

        if (blob.size > 2 * 1024 * 1024) {
            toast('error', 'This file is larger than 2 MB — download it to inspect.');
            return;
        }

        const text = await blob.text();
        showModal(`<h3>Report file</h3><pre class="log-view">${esc(text)}</pre>`);
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- applications / access gate ----------

function toDateTimeLocal(value) {
    if (!value) return '';
    const d = tzDate(String(value));
    if (!d) return '';
    const parts = zonedParts(d);
    return `${parts.year}-${parts.month}-${parts.day}T${parts.hour}:${parts.minute}`;
}

function zonedParts(date) {
    const options = {
        year: 'numeric',
        month: '2-digit',
        day: '2-digit',
        hour: '2-digit',
        minute: '2-digit',
        second: '2-digit',
        hourCycle: 'h23'
    };
    let formatter;
    try {
        formatter = new Intl.DateTimeFormat('en-CA', currentTimeZone
            ? { ...options, timeZone: currentTimeZone }
            : options);
    } catch {
        formatter = new Intl.DateTimeFormat('en-CA', options);
    }

    const result = {};
    for (const part of formatter.formatToParts(date)) {
        if (part.type !== 'literal') result[part.type] = part.value;
    }
    return result;
}

// Converts a datetime-local wall-clock value (YYYY-MM-DDTHH:mm[:ss]) interpreted in
// currentTimeZone to a real Date instant. Handles DST boundaries by refining the offset once.
function zonedWallTimeToDate(raw) {
    const match = /^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})(?::(\d{2}))?/.exec(String(raw || '').trim());
    if (!match) throw new Error('Invalid date/time value.');

    const [, year, month, day, hour, minute, second = '00'] = match;
    const guess = Date.UTC(
        Number(year),
        Number(month) - 1,
        Number(day),
        Number(hour),
        Number(minute),
        Number(second));
    if (!currentTimeZone) {
        const direct = new Date(guess);
        if (isNaN(direct.getTime())) throw new Error('Invalid date/time value.');
        return direct;
    }

    const offsetAt = (millis) => {
        const parts = zonedParts(new Date(millis));
        const asUtc = Date.UTC(
            Number(parts.year),
            Number(parts.month) - 1,
            Number(parts.day),
            Number(parts.hour),
            Number(parts.minute),
            Number(parts.second));
        return asUtc - Math.floor(millis / 1000) * 1000;
    };

    let instant = guess - offsetAt(guess);
    instant = guess - offsetAt(instant);
    const result = new Date(instant);
    if (isNaN(result.getTime())) throw new Error('Invalid date/time value.');
    return result;
}

function parseDateTimeInput(id) {
    const raw = val(id);
    if (!raw) return null;
    return zonedWallTimeToDate(raw).toISOString();
}

function optionalNumber(id) {
    const raw = val(id);
    if (!raw) return null;
    const n = Number(raw);
    if (!Number.isFinite(n)) throw new Error('Expected a numeric value.');
    return n;
}

const APPLICATION_STATUS_LABELS = {
    draft: 'Draft',
    open: 'Open',
    paused: 'Paused',
    closed: 'Closed',
    archived: 'Archived',
    pending: 'Pending',
    in_review: 'In review',
    approved: 'Approved',
    rejected: 'Rejected',
    withdrawn: 'Withdrawn',
    completed: 'Survey completed',
    active: 'Active',
    expired: 'Expired',
    revoked: 'Revoked'
};
const QUESTION_TYPE_LABELS = {
    text: 'Text',
    number: 'Number',
    single_choice: 'Single choice',
    multi_choice: 'Multiple choice',
    confirm: 'Yes / No',
    rating: 'Rating (1–5 / 1–10)'
};
const PERMISSION_GROUPS = [
    {
        label: 'Account',
        options: [
            { value: 'auth.register', label: 'Registration' },
            { value: 'auth.login', label: 'Authorization / login' }
        ]
    },
    {
        label: 'Game access',
        options: [
            { value: 'servers.list', label: 'Server list and status' },
            { value: 'game.auth', label: 'Game server authorization' }
        ]
    },
    {
        label: 'Downloads',
        options: [
            { value: 'downloads.launcher', label: 'Download launcher / client' },
            { value: 'downloads.builds', label: 'Download clean build archives' }
        ]
    },
    {
        label: 'Telegram bot commands',
        options: [
            { value: 'bot.apply', label: '/apply — recruitment applications' },
            { value: 'bot.survey', label: '/survey — quality surveys' },
            { value: 'bot.download', label: '/download — client download menu' },
            { value: 'bot.servers', label: '/servers — server status' },
            { value: 'bot.profile', label: '/profile — player profile' },
            { value: 'bot.settings', label: '/settings — notification settings' },
            { value: 'bot.support', label: '/support — support tickets' },
            { value: 'bot.unlink', label: '/unlink — unlink Telegram' },
            { value: 'bot.help', label: '/help — command reference' }
        ]
    }
];
const ALL_PERMISSIONS = PERMISSION_GROUPS.flatMap(group => group.options.map(option => option.value));
const CAMPAIGN_STATUSES = ['draft', 'open', 'paused', 'closed', 'archived'];
const QUESTION_TEMPLATES = {
    nick: {
        title: 'Nickname', help: 'How should we call you in game?', type: 'text', required: true,
        config: { minLength: 2, maxLength: 32 }
    },
    age: {
        title: 'Age', help: 'Enter your age as a number', type: 'number', required: true,
        config: { min: 10, max: 99, integerOnly: true }
    },
    single: {
        title: 'Favorite mode', help: 'Choose one option', type: 'single_choice', required: true,
        config: { options: [{ value: '', label: '' }, { value: '', label: '' }] }
    },
    multi: {
        title: 'What are you interested in?', help: 'You can choose multiple options', type: 'multi_choice', required: true,
        config: { options: [{ value: '', label: '' }, { value: '', label: '' }], minSelected: 1, maxSelected: 2 }
    },
    confirm: {
        title: 'I agree to the rules', help: '', type: 'confirm', required: true, config: {}
    },
    rating5: {
        title: 'Rate the build', help: 'How did you like the build?', type: 'rating', required: true,
        config: { min: 1, max: 5, minLabel: 'Poor', maxLabel: 'Excellent' }
    },
    rating10: {
        title: 'Rate the project', help: 'On a scale from 1 to 10', type: 'rating', required: true,
        config: { min: 1, max: 10, minLabel: 'Very poor', maxLabel: 'Excellent' }
    }
};

function applicationKindLabel(kind) {
    return String(kind || '').toLowerCase() === 'survey' ? 'Survey' : 'Recruitment';
}

function applicationKindBadge(kind) {
    const key = String(kind || '').toLowerCase() === 'survey' ? 'survey' : 'recruitment';
    return `<span class="question-badge ${key === 'survey' ? 'question-badge-survey' : 'question-badge-active'}">${applicationKindLabel(key)}</span>`;
}

function permissionShortLabel(permission) {
    switch (String(permission || '').toLowerCase()) {
        case 'all': return 'All';
        case 'auth.register': return 'Registration';
        case 'auth.login': return 'Login';
        case 'servers.list': return 'Servers';
        case 'game.auth': return 'Game auth';
        case 'downloads.launcher': return 'Launcher';
        case 'downloads.builds': return 'Builds';
        case 'bot.apply': return '/apply';
        case 'bot.survey': return '/survey';
        case 'bot.download': return '/download';
        case 'bot.servers': return '/servers';
        case 'bot.profile': return '/profile';
        case 'bot.settings': return '/settings';
        case 'bot.support': return '/support';
        case 'bot.unlink': return '/unlink';
        case 'bot.help': return '/help';
        case 'applications.view': return 'Recruitments view';
        case 'applications.manage': return 'Recruitments manage';
        case 'announcements.view': return 'Announcements view';
        case 'announcements.manage': return 'Announcements manage';
        default: return String(permission || '').replace(/_/g, ' ');
    }
}

function permissionCheckboxesHtml(prefix, selectedPermissions, disabled = false) {
    const selected = new Set((selectedPermissions || []).map(value => String(value || '').toLowerCase()));
    const allSelected = selected.has('all') ||
        ALL_PERMISSIONS.every(permission => selected.has(permission));
    return PERMISSION_GROUPS.map(group => `
        <div class="permission-group">
            <strong>${esc(group.label)}</strong>
            <div class="settings-checks">
                ${group.options.map(option => {
                    const checked = selected.has(option.value) || allSelected;
                    return `<label class="check-inline">
                        <input type="checkbox" class="permission-checkbox" data-permission-group="${esc(prefix)}" value="${esc(option.value)}" ${checked ? 'checked' : ''} ${disabled ? 'disabled' : ''}>
                        ${esc(option.label)}
                    </label>`;
                }).join('')}
            </div>
        </div>`).join('');
}

function selectedPermissions(prefix) {
    const checked = Array.from(document.querySelectorAll(`.permission-checkbox[data-permission-group="${prefix}"]:checked`))
        .map(input => input.value)
        .filter(Boolean);
    if (checked.length === ALL_PERMISSIONS.length) return ['all'];
    return checked;
}

function applicationStatusLabel(status) {
    const key = String(status || '').toLowerCase();
    return APPLICATION_STATUS_LABELS[key] || key || '—';
}

function applicationStatusBadge(status) {
    const key = String(status || '').toLowerCase();
    return `<span class="app-status app-status-${esc(key)}">${esc(applicationStatusLabel(key))}</span>`;
}

function questionTypeLabel(type) {
    const key = String(type || '').toLowerCase();
    return QUESTION_TYPE_LABELS[key] || key || '—';
}

function campaignStatusOptions(selected) {
    return CAMPAIGN_STATUSES.map(status =>
        `<option value="${status}" ${selected === status ? 'selected' : ''}>${esc(applicationStatusLabel(status))}</option>`
    ).join('');
}

function chatTypeLabel(type) {
    switch (String(type || '').toLowerCase()) {
        case 'group': return 'Group';
        case 'supergroup': return 'Supergroup';
        case 'channel': return 'Channel';
        default: return type || 'Chat';
    }
}

function chatBotStatusLabel(status) {
    switch (String(status || '').toLowerCase()) {
        case 'member': return 'Bot is a member';
        case 'administrator': return 'Bot is an administrator';
        case 'left': return 'Bot was removed';
        case 'kicked': return 'Bot was banned';
        default: return status || 'unknown';
    }
}

const TRANSLIT_SLUG_MAP = {
    'а': 'a', 'б': 'b', 'в': 'v', 'г': 'g', 'д': 'd', 'е': 'e', 'ё': 'e',
    'ж': 'zh', 'з': 'z', 'и': 'i', 'й': 'y', 'к': 'k', 'л': 'l', 'м': 'm',
    'н': 'n', 'о': 'o', 'п': 'p', 'р': 'r', 'с': 's', 'т': 't', 'у': 'u',
    'ф': 'f', 'х': 'h', 'ц': 'ts', 'ч': 'ch', 'ш': 'sh', 'щ': 'sch',
    'ъ': '', 'ы': 'y', 'ь': '', 'э': 'e', 'ю': 'yu', 'я': 'ya'
};

function transliterateSlug(text) {
    return String(text || '')
        .toLowerCase()
        .split('')
        .map(ch => (TRANSLIT_SLUG_MAP[ch] !== undefined ? TRANSLIT_SLUG_MAP[ch] : ch))
        .join('')
        .replace(/[^a-z0-9]+/g, '-')
        .replace(/-+/g, '-')
        .replace(/^-|-$/g, '')
        .slice(0, 80)
        .replace(/-$/g, '');
}

async function loadApplications() {
    if (!can('applications.view')) {
        toast('error', 'The applications.view permission is required.');
        return;
    }

    switch (applicationsTab) {
        case 'campaigns':
            await loadApplicationCampaigns();
            break;
        case 'submissions':
            await loadApplicationSubmissions();
            break;
        case 'access':
            await loadAccessGate();
            break;
    }
}

async function switchApplicationsTab(tab) {
    if (!['campaigns', 'submissions', 'access'].includes(tab)) return;
    applicationsTab = tab;
    document.querySelectorAll('.applications-tabs [data-action="applications-tab"]').forEach(btn => {
        btn.classList.toggle('active', btn.dataset.tab === tab);
    });
    ['campaigns', 'submissions', 'access'].forEach(name => {
        const panel = document.getElementById(`applications-panel-${name}`);
        if (panel) panel.hidden = name !== tab;
    });
    await loadApplications();
}

async function loadApplicationCampaigns() {
    const tbody = document.querySelector('#application-campaigns-table tbody');
    if (tbody) tbody.innerHTML = '<tr><td colspan="9" class="muted">Loading…</td></tr>';

    try {
        const campaigns = await api('/admin/applications/campaigns');
        applicationCampaigns = Array.isArray(campaigns) ? campaigns : [];
        renderApplicationCampaigns();
        renderApplicationsCampaignFilter();
    } catch (e) {
        if (tbody) tbody.innerHTML = `<tr><td colspan="9" class="muted">${esc(e.message)}</td></tr>`;
        toast('error', e.message);
    }
}

function renderApplicationsCampaignFilter() {
    const select = document.getElementById('applications-campaign-filter');
    if (!select) return;
    const current = applicationsCampaignId;
    select.innerHTML = '<option value="">All recruitments and surveys</option>' +
        applicationCampaigns.map(c =>
            `<option value="${c.id}">${esc(c.title)}</option>`).join('');
    select.value = current;
}

function renderApplicationCampaigns() {
    const tbody = document.querySelector('#application-campaigns-table tbody');
    if (!tbody) return;
    if (!applicationCampaigns.length) {
        tbody.innerHTML = '<tr><td colspan="9" class="muted">No recruitments or surveys yet.</td></tr>';
        return;
    }

    const manage = can('applications.manage');
    tbody.innerHTML = applicationCampaigns.map(c => {
        const actions = [
            `<button class="btn btn-sm btn-primary" data-action="edit-application-campaign" data-id="${c.id}">Open</button>`
        ];
        if (manage) {
            actions.push(`<button class="btn btn-sm" data-action="clone-application-campaign" data-id="${c.id}">Clone</button>`);
            actions.push(`<button class="btn btn-sm btn-danger" data-action="delete-application-campaign" data-id="${c.id}">Delete</button>`);
        }
        const isSurvey = String(c.kind || '').toLowerCase() === 'survey';
        const permissions = Array.isArray(c.permissions) ? c.permissions : [];
        const permissionLabel = isSurvey
            ? '—'
            : (permissions.length
                ? permissions.slice(0, 3).map(permissionShortLabel).join(', ') +
                  (permissions.length > 3 ? ` +${permissions.length - 3}` : '')
                : 'None');
        const countLabel = isSurvey
            ? `${c.applicationCount || 0}`
            : `${c.applicationCount || 0} · approved ${c.approvedCount || 0}${c.maxApproved ? `/${c.maxApproved}` : ''}`;
        return `<tr>
            <td>${c.id}</td>
            <td><strong>${esc(c.title)}</strong></td>
            <td>${applicationKindBadge(c.kind)}</td>
            <td>${applicationStatusBadge(c.status)}</td>
            <td>${c.questionCount || 0}</td>
            <td>${esc(countLabel)}</td>
            <td>${esc(permissionLabel)}</td>
            <td>${fmtTimestamp(c.updatedAt)}</td>
            <td><div class="btn-group">${actions.join('')}</div></td>
        </tr>`;
    }).join('');
}

function selectedCampaignAnnouncementChatIds() {
    return Array.from(document.querySelectorAll('.campaign-announcement-chat:checked'))
        .map(input => Number(input.value))
        .filter(id => Number.isFinite(id) && id !== 0);
}

function renderCampaignAnnouncementChats(selectedIds = []) {
    const host = document.getElementById('campaign-announcement-chats');
    if (!host) return;
    const selected = new Set((selectedIds || []).map(id => Number(id)));
    if (!applicationAnnouncementChats.length) {
        host.innerHTML = '<p class="muted">No known chats yet. Add the bot to a group/channel or enter a chat ID below.</p>';
        return;
    }
    host.innerHTML = applicationAnnouncementChats.map(chat => {
        const available = !!chat.isAnnouncementEnabled &&
            (chat.botStatus === 'member' || chat.botStatus === 'administrator');
        return `<div class="announcement-chat-row${available ? '' : ' is-disabled'}">
            <label class="announcement-chat-label">
                <input type="checkbox" class="campaign-announcement-chat" value="${esc(chat.chatId)}" ${selected.has(Number(chat.chatId)) ? 'checked' : ''} ${available ? '' : 'disabled'}>
                <span>
                    <strong>${esc(chat.title || `Chat ${chat.chatId}`)}</strong>
                    <small>${esc(chatTypeLabel(chat.chatType))} · ID ${esc(chat.chatId)}${chat.defaultThreadId ? ` · topic ${esc(chat.defaultThreadId)}` : ''} · ${esc(chatBotStatusLabel(chat.botStatus))}${chat.isAnnouncementEnabled ? '' : ' · announcements disabled'}</small>
                </span>
            </label>
            ${can('applications.manage') ? `<button type="button" class="btn btn-sm btn-danger" data-action="remove-announcement-chat" data-chat="${esc(chat.chatId)}" title="Remove chat from the list">×</button>` : ''}
        </div>`;
    }).join('');
}

async function addCampaignAnnouncementChat() {
    const chatIdRaw = val('campaign-announcement-chat-id');
    const chatId = Number(chatIdRaw);
    if (!chatIdRaw || !Number.isFinite(chatId) || chatId === 0) {
        toast('error', 'Enter a valid chat ID, for example -1001234567890.');
        return;
    }
    const threadIdRaw = val('campaign-announcement-thread-id');
    const threadId = threadIdRaw ? Number(threadIdRaw) : null;
    if (threadIdRaw && (!Number.isFinite(threadId) || threadId <= 0)) {
        toast('error', 'Topic ID must be a positive number.');
        return;
    }
    try {
        const chat = await api('/admin/applications/announcement-chats', {
            method: 'POST',
            body: JSON.stringify({
                chatId,
                defaultThreadId: threadId || null,
                chatType: threadId ? 'supergroup' : undefined
            })
        });
        const existingIndex = applicationAnnouncementChats.findIndex(item => Number(item.chatId) === Number(chat.chatId));
        if (existingIndex >= 0) applicationAnnouncementChats[existingIndex] = chat;
        else applicationAnnouncementChats.push(chat);
        if (applicationEditor) applicationEditor.chats = applicationAnnouncementChats;
        const selected = new Set(selectedCampaignAnnouncementChatIds());
        selected.add(Number(chat.chatId));
        if (applicationEditor) {
            applicationEditor.selectedChatIds = new Set(selected);
        }
        renderCampaignAnnouncementChats(Array.from(selected));
        renderCampaignAnnouncementPreview();
        const chatInput = document.getElementById('campaign-announcement-chat-id');
        const threadInput = document.getElementById('campaign-announcement-thread-id');
        if (chatInput) chatInput.value = '';
        if (threadInput) threadInput.value = '';
        toast('success', 'Chat added to the list.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function removeCampaignAnnouncementChat(chatId) {
    if (!confirm(`Remove chat ${chatId} from known chats?`)) return;
    try {
        await api(`/admin/applications/announcement-chats/${encodeURIComponent(chatId)}`, { method: 'DELETE' });
        applicationAnnouncementChats = applicationAnnouncementChats
            .filter(chat => Number(chat.chatId) !== Number(chatId));
        if (applicationEditor) applicationEditor.chats = applicationAnnouncementChats;
        const selected = selectedCampaignAnnouncementChatIds()
            .filter(id => Number(id) !== Number(chatId));
        if (applicationEditor) {
            applicationEditor.selectedChatIds = new Set(selected);
        }
        renderCampaignAnnouncementChats(selected);
        renderCampaignAnnouncementPreview();
        toast('success', 'Chat removed.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function sendCampaignAnnouncement(campaignId) {
    if (!campaignId) {
        toast('error', 'Save the recruitment first, then send the announcement.');
        return;
    }
    const chatIds = selectedCampaignAnnouncementChatIds();
    if (!chatIds.length) {
        toast('error', 'Select at least one chat for the announcement.');
        return;
    }
    try {
        const result = await api(`/admin/applications/campaigns/${campaignId}/announce`, {
            method: 'POST',
            body: JSON.stringify({
                chatIds,
                messageText: val('campaign-announcement-text') || null
            })
        });
        toast('success', result?.message || `Announcement queued: ${result?.queued ?? 0}`);
    } catch (e) {
        toast('error', e.message);
    }
}

function defaultApplicationCampaign(kind = 'recruitment') {
    return {
        slug: '', title: '', description: '', status: 'draft',
        kind: kind === 'survey' ? 'survey' : 'recruitment',
        grantsAccess: false, permissions: [], requireLinkedAccount: false, maxApproved: null,
        allowResubmitAfterReject: false, resubmitCooldownHours: 0,
        welcomeMessage: '', approvedMessage: '', rejectedMessage: '', completionMessage: '',
        announceOnOpen: false, announcementChatIds: [], announcementText: '',
        startsAt: null, endsAt: null
    };
}

function syncApplicationEditorLegacyState() {
    if (!applicationEditor) return;
    currentQuestionsCampaign = applicationEditor.campaign;
    currentQuestions = applicationEditor.questions;
    editingQuestionId = applicationEditor.editingQuestionId;
    questionsModalNotice = applicationEditor.notice;
    applicationAnnouncementChats = applicationEditor.chats || [];
    campaignModalIsNew = !!applicationEditor.isNew;
    campaignSlugTouched = !applicationEditor.isNew;
}

async function openApplicationEditor(
    id = null,
    kind = 'recruitment',
    initialTab = 'settings',
    notice = null
) {
    try {
        let campaign = id
            ? await api(`/admin/applications/campaigns/${id}`)
            : defaultApplicationCampaign(kind);
        let chats = [];
        if (can('applications.manage')) {
            try {
                const loaded = await api('/admin/applications/announcement-chats');
                chats = Array.isArray(loaded) ? loaded : [];
            } catch (e) {
                console.warn('Failed to load announcement chats:', e);
            }
        }
        applicationEditor = {
            id: id ? Number(id) : null,
            isNew: !id,
            campaign,
            questions: campaign.questions || [],
            activeTab: initialTab || 'settings',
            notice,
            editingQuestionId: null,
            chats,
            selectedChatIds: new Set((campaign.announcementChatIds || []).map(Number)),
            responseView: 'summary',
            summary: null,
            summaryLoading: false,
            responses: null,
            responsesPage: 1,
            responsesTotalPages: 0,
            responsesStatus: '',
            responsesQuery: '',
            selectedApplication: null
        };
        syncApplicationEditorLegacyState();
        renderApplicationEditor();
        if (applicationEditor.activeTab === 'responses' && !applicationEditor.isNew) {
            await refreshApplicationEditorResponses();
        }
    } catch (e) {
        toast('error', e.message);
    }
}

function applicationEditorNoticeMarkup() {
    const notice = applicationEditor?.notice;
    if (!notice) return '';
    const type = notice.type || 'info';
    return `<div id="application-editor-notice" class="modal-notice modal-notice-${esc(type)}" role="alert">${esc(notice.text)}</div>`;
}

function setApplicationEditorNotice(type, text) {
    if (!applicationEditor) return;
    applicationEditor.notice = text ? { type, text } : null;
    const host = document.querySelector('.application-editor-dialog .application-editor-notice-host');
    if (!host) return;
    host.innerHTML = applicationEditorNoticeMarkup();
}

function collectApplicationEditorSettings() {
    if (!applicationEditor) return;
    const c = applicationEditor.campaign;
    const has = id => !!document.getElementById(id);
    const text = id => document.getElementById(id)?.value ?? '';
    if (has('campaign-title')) c.title = text('campaign-title');
    if (has('campaign-slug')) c.slug = text('campaign-slug');
    if (has('campaign-description')) c.description = text('campaign-description');
    if (has('campaign-status')) c.status = text('campaign-status');
    if (has('campaign-starts')) c.startsAt = parseDateTimeInput('campaign-starts');
    if (has('campaign-ends')) c.endsAt = parseDateTimeInput('campaign-ends');
    if (has('campaign-linked')) c.requireLinkedAccount = !!document.getElementById('campaign-linked')?.checked;
    if (document.querySelector('.permission-checkbox[data-permission-group="recruitment-permissions"]')) {
        c.permissions = selectedPermissions('recruitment-permissions');
        c.grantsAccess = c.permissions.length > 0;
    }
    if (has('campaign-max-approved')) c.maxApproved = optionalNumber('campaign-max-approved');
    if (has('campaign-resubmit')) c.allowResubmitAfterReject = !!document.getElementById('campaign-resubmit')?.checked;
    if (has('campaign-cooldown')) c.resubmitCooldownHours = optionalNumber('campaign-cooldown') ?? 0;
    if (has('campaign-welcome')) c.welcomeMessage = text('campaign-welcome');
    if (has('campaign-approved-message')) c.approvedMessage = text('campaign-approved-message');
    if (has('campaign-rejected-message')) c.rejectedMessage = text('campaign-rejected-message');
    if (has('campaign-completion-message')) c.completionMessage = text('campaign-completion-message');
    if (has('campaign-announcement-text')) c.announcementText = text('campaign-announcement-text');
    if (has('campaign-announce-on-open')) c.announceOnOpen = !!document.getElementById('campaign-announce-on-open')?.checked;
    if (document.querySelector('.campaign-announcement-chat')) {
        applicationEditor.selectedChatIds = new Set(selectedCampaignAnnouncementChatIds());
    }
}

function renderApplicationEditorSettingsTab(c) {
    const isSurvey = String(c.kind || '').toLowerCase() === 'survey';
    const isNew = !!applicationEditor?.isNew;
    const manage = can('applications.manage');
    const disabled = manage ? '' : 'disabled';
    return `
        <div class="application-editor-section">
            <div class="settings-checks">
                <span>${applicationKindBadge(c.kind)}</span>
                <span class="muted">${isSurvey
                    ? 'Survey: no moderation, one response per Telegram account.'
                    : 'Recruitment: applications require manual review and can grant permissions on approval.'}</span>
            </div>
            <div class="question-editor-grid">
                <div class="form-group full"><label for="campaign-title">Title</label><input id="campaign-title" value="${esc(c.title || '')}" maxlength="200" placeholder="${isSurvey ? 'Post-beta survey' : 'Beta recruitment'}" ${disabled}></div>
                <div class="form-group full compact-field"><label for="campaign-slug">Technical identifier</label><input id="campaign-slug" value="${esc(c.slug || '')}" maxlength="80" placeholder="${isSurvey ? 'survey-season-1' : 'beta-2026'}" ${disabled}><small class="hint">Generated from the title on creation; you can edit it manually.</small></div>
                <div class="form-group"><label for="campaign-status">Status</label><select id="campaign-status" ${disabled}>${isNew ? '<option value="draft">Draft</option>' : campaignStatusOptions(c.status)}</select></div>
                <div class="form-group"><label for="campaign-starts">Starts at</label><input id="campaign-starts" type="datetime-local" value="${toDateTimeLocal(c.startsAt)}" ${disabled}></div>
                <div class="form-group"><label for="campaign-ends">Ends at</label><input id="campaign-ends" type="datetime-local" value="${toDateTimeLocal(c.endsAt)}" ${disabled}></div>
                <div class="form-group full"><label for="campaign-description">Description</label><textarea id="campaign-description" rows="3" ${disabled}>${esc(c.description || '')}</textarea></div>
            </div>
            <div class="settings-checks">
                <label class="check-inline"><input type="checkbox" id="campaign-linked" ${c.requireLinkedAccount ? 'checked' : ''} ${disabled}> Require a linked game account</label>
            </div>
            ${isSurvey ? `
                <div class="question-editor">
                    <div class="form-group full"><label for="campaign-completion-message">Message after completion</label><textarea id="campaign-completion-message" rows="3" maxlength="4000" placeholder="Thank you! Your answers have been recorded." ${disabled}>${esc(c.completionMessage || '')}</textarea><small class="hint">Shown to the player immediately after submitting the survey. Leave empty for the default message.</small></div>
                </div>` : `
                <div class="question-editor-grid">
                    <div class="form-group"><label for="campaign-max-approved">Max approved (empty = unlimited)</label><input id="campaign-max-approved" type="number" min="1" value="${c.maxApproved ?? ''}" ${disabled}></div>
                    <div class="form-group"><label for="campaign-cooldown">Resubmission cooldown (hours)</label><input id="campaign-cooldown" type="number" min="0" value="${c.resubmitCooldownHours ?? 0}" ${disabled}></div>
                </div>
                <div class="settings-checks">
                    <label class="check-inline"><input type="checkbox" id="campaign-resubmit" ${c.allowResubmitAfterReject ? 'checked' : ''} ${disabled}> Allow reapplication after rejection</label>
                </div>
                <div class="question-editor">
                    <h4>Permissions granted on approval</h4>
                    <p class="hint">Approved players receive the selected permissions in addition to the default user permissions. Changes affect future approvals only; permissions already granted remain active until the application/campaign is revoked or deleted.</p>
                    <div class="permission-groups">
                        ${permissionCheckboxesHtml('recruitment-permissions', c.permissions || (c.grantsAccess ? ['all'] : []), !manage)}
                    </div>
                </div>
                <div class="question-editor">
                    <div class="question-editor-grid">
                        <div class="form-group full"><label for="campaign-welcome">Welcome message</label><textarea id="campaign-welcome" rows="2" ${disabled}>${esc(c.welcomeMessage || '')}</textarea></div>
                        <div class="form-group"><label for="campaign-approved-message">Approval message</label><textarea id="campaign-approved-message" rows="2" ${disabled}>${esc(c.approvedMessage || '')}</textarea></div>
                        <div class="form-group"><label for="campaign-rejected-message">Rejection message</label><textarea id="campaign-rejected-message" rows="2" ${disabled}>${esc(c.rejectedMessage || '')}</textarea></div>
                    </div>
                </div>`}
            ${manage ? `<div class="btn-group application-editor-footer">
                <button type="button" class="btn btn-primary" data-action="save-application-campaign-editor">Save settings</button>
            </div>` : ''}
        </div>`;
}

function renderApplicationEditorQuestionsTab() {
    const c = applicationEditor.campaign;
    if (applicationEditor.isNew) {
        return '<div class="application-editor-section"><p class="muted">Save recruitment settings first, then add questions.</p></div>';
    }
    const questions = applicationEditor.questions || [];
    const q = editingQuestionId
        ? questions.find(item => Number(item.id) === Number(editingQuestionId))
        : null;
    const type = q?.questionType || 'text';
    const cfg = q?.config || {};
    questionOptionDraft = (cfg.options || []).map(option => ({
        value: String(option.value ?? ''),
        label: String(option.label ?? option.value ?? '')
    }));
    const canManage = can('applications.manage');
    const list = questions.length
        ? questions.map((item, index) => {
            const hasAnswers = !!item.hasAnswers || Number(item.answerCount || 0) > 0;
            const badge = item.isActive
                ? '<span class="question-badge question-badge-active">Active</span>'
                : `<span class="question-badge question-badge-hidden">${hasAnswers ? 'Hidden (has answers)' : 'Hidden'}</span>`;
            return `<div class="question-card${item.isActive ? '' : ' is-hidden'}">
                <div class="question-card-main">
                    <strong>${index + 1}. ${esc(item.title)} ${badge}</strong>
                    <small>${esc(questionTypeLabel(item.questionType))} · ${item.isRequired ? 'required' : 'optional'}${hasAnswers ? ` · answers: ${Number(item.answerCount || 0) || 'yes'}` : ''}</small>
                </div>
                ${canManage ? `<div class="question-card-actions">
                    <button class="btn btn-sm" data-action="question-move-up" data-index="${index}" ${index === 0 ? 'disabled' : ''}>↑</button>
                    <button class="btn btn-sm" data-action="question-move-down" data-index="${index}" ${index === questions.length - 1 ? 'disabled' : ''}>↓</button>
                    <button class="btn btn-sm" data-action="edit-application-question" data-id="${item.id}">Edit</button>
                    ${item.isActive
                        ? `<button class="btn btn-sm btn-danger" data-action="delete-application-question" data-id="${item.id}" title="${hasAnswers ? 'Will be hidden because answers already exist' : ''}">Delete</button>`
                        : `<button class="btn btn-sm" data-action="restore-application-question" data-id="${item.id}">Restore</button>`}
                </div>` : ''}
            </div>`;
        }).join('')
        : '<p class="muted">No questions yet.</p>';

    const editor = canManage ? `
        <div class="question-editor">
            <h4>${q ? `Edit question #${q.id}` : 'New question'}</h4>
            <div class="question-templates">
                <span class="muted">Quick templates:</span>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="nick">Text / Nickname</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="age">Number / Age</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="single">Single choice</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="multi">Multiple choice</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="confirm">Yes / No</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="rating5">Rating 1–5</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="rating10">Rating 1–10</button>
            </div>
            <div class="question-editor-grid">
                <div class="form-group full"><label for="question-title">Question text</label><input id="question-title" maxlength="300" value="${esc(q?.title || '')}" placeholder="For example, Rate the build"></div>
                <div class="form-group full"><label for="question-help">Help text (optional)</label><input id="question-help" maxlength="2000" value="${esc(q?.helpText || '')}" placeholder="Short explanation for the player"></div>
                <div class="form-group"><label for="question-type">Question type</label>
                    <select id="question-type">
                        ${['text', 'number', 'single_choice', 'multi_choice', 'confirm', 'rating'].map(t =>
                            `<option value="${t}" ${type === t ? 'selected' : ''}>${esc(questionTypeLabel(t))}</option>`).join('')}
                    </select>
                </div>
                <div class="form-group check-row"><input type="checkbox" id="question-required" ${q ? (q.isRequired ? 'checked' : '') : 'checked'}><label class="inline" for="question-required">Required question</label></div>
                <div class="form-group check-row"><input type="checkbox" id="question-active" ${q ? (q.isActive ? 'checked' : '') : 'checked'}><label class="inline" for="question-active">Active</label></div>

                <div class="form-group" data-question-config="text"><label for="question-min-length">Min length</label><input id="question-min-length" type="number" min="0" value="${cfg.minLength ?? 0}"></div>
                <div class="form-group" data-question-config="text"><label for="question-max-length">Max length</label><input id="question-max-length" type="number" min="1" value="${cfg.maxLength ?? 500}"></div>

                <div class="form-group" data-question-config="number"><label for="question-min">Minimum</label><input id="question-min" type="number" step="any" value="${cfg.min ?? ''}"></div>
                <div class="form-group" data-question-config="number"><label for="question-max">Maximum</label><input id="question-max" type="number" step="any" value="${cfg.max ?? ''}"></div>
                <div class="form-group check-row" data-question-config="number"><input type="checkbox" id="question-integer" ${cfg.integerOnly ? 'checked' : ''}><label class="inline" for="question-integer">Integer only</label></div>

                <div class="form-group" data-question-config="rating"><label for="question-rating-max">Rating scale</label>
                    <select id="question-rating-max">
                        <option value="5" ${Number(cfg.max || 5) === 5 ? 'selected' : ''}>1–5</option>
                        <option value="10" ${Number(cfg.max || 5) === 10 ? 'selected' : ''}>1–10</option>
                    </select>
                </div>
                <div class="form-group" data-question-config="rating"><label for="question-rating-min-label">Low label</label><input id="question-rating-min-label" maxlength="80" value="${esc(cfg.minLabel || 'Poor')}"></div>
                <div class="form-group" data-question-config="rating"><label for="question-rating-max-label">High label</label><input id="question-rating-max-label" maxlength="80" value="${esc(cfg.maxLabel || 'Excellent')}"></div>

                <div class="form-group full" data-question-config="choice">
                    <div class="question-options-head">
                        <label>Answer options</label>
                        <button type="button" class="btn btn-sm" data-action="add-question-option">+ Add option</button>
                    </div>
                    <div id="question-options-list" class="question-options-list"></div>
                </div>
                <div class="form-group" data-question-config="multi_choice"><label for="question-min-selected">Minimum selected</label><input id="question-min-selected" type="number" min="0" value="${cfg.minSelected ?? 0}"></div>
                <div class="form-group" data-question-config="multi_choice"><label for="question-max-selected">Maximum selected</label><input id="question-max-selected" type="number" min="1" value="${cfg.maxSelected ?? ''}"></div>
                <div class="form-group full">
                    <label>Telegram preview</label>
                    <div id="question-preview" class="tg-preview"></div>
                </div>
            </div>
            <div class="btn-group">
                <button class="btn btn-primary" data-action="save-application-question" data-id="${q?.id || ''}">${q ? 'Save question' : 'Add question'}</button>
                ${q ? '<button class="btn" data-action="cancel-edit-question">Cancel editing</button>' : ''}
            </div>
        </div>` : '';

    return `<div class="application-editor-section">
        <div class="application-modal-actions"><span class="muted">Questions: ${questions.length}${String(c.kind).toLowerCase() === 'survey' ? ' · survey' : ''}</span></div>
        ${list}
        ${editor}
    </div>`;
}

function renderApplicationEditorAnnouncementsTab(c) {
    const manage = can('applications.manage');
    const isSurvey = String(c.kind || '').toLowerCase() === 'survey';
    const defaultAnnouncement = isSurvey
        ? `Survey "${c.title || '...'}" is now open. Complete it and share your feedback!`
        : `Recruitment "${c.title || '...'}" is now open. Apply now!`;
    if (!manage) {
        return '<div class="application-editor-section"><p class="muted">The applications.manage permission is required to manage announcements.</p></div>';
    }
    return `<div class="application-editor-section">
        <h4>Telegram announcement</h4>
        <p class="hint">Select chats for the announcement. If no chats are selected when the recruitment opens, the announcement is sent to every available bot chat.</p>
        <div id="campaign-announcement-chats" class="announcement-chat-list"></div>
        <div class="announcement-chat-add">
            <div class="form-group"><label for="campaign-announcement-chat-id">Chat ID</label><input id="campaign-announcement-chat-id" type="text" placeholder="-1001234567890"></div>
            <div class="form-group"><label for="campaign-announcement-thread-id">Topic (thread ID, optional)</label><input id="campaign-announcement-thread-id" type="number" min="1" placeholder="42"></div>
            <button type="button" class="btn" data-action="add-announcement-chat">Add chat</button>
        </div>
        <div class="form-group"><label for="campaign-announcement-text">Announcement text (up to 3500 characters)</label><textarea id="campaign-announcement-text" rows="3" maxlength="3500" placeholder="${esc(defaultAnnouncement)}">${esc(c.announcementText || '')}</textarea></div>
        <div class="settings-checks">
            <label class="check-inline"><input type="checkbox" id="campaign-announce-on-open" ${c.announceOnOpen ? 'checked' : ''}> Send automatically when opened</label>
        </div>
        <p class="hint">If the start time is in the future, the automatic announcement is sent only after it begins. Reopening after a pause does not repeat an already sent automatic announcement; manual sending remains available below.</p>
        <div class="form-group">
            <label>Message preview</label>
            <div id="campaign-announcement-preview" class="tg-preview"></div>
        </div>
        <div class="downloads-settings-actions">
            <button type="button" class="btn btn-primary" data-action="save-application-campaign-editor">Save settings</button>
            <button type="button" class="btn" data-action="send-campaign-announcement" data-id="${applicationEditor.id || ''}" ${applicationEditor.id ? '' : 'disabled title="Save the recruitment or survey first"'}>Send announcement now</button>
        </div>
    </div>`;
}

function renderCampaignAnnouncementPreview() {
    const host = document.getElementById('campaign-announcement-preview');
    if (!host || !applicationEditor) return;
    const c = applicationEditor.campaign;
    const isSurvey = String(c.kind || '').toLowerCase() === 'survey';
    const body = val('campaign-announcement-text') || (isSurvey
        ? `Survey "${c.title || '...'}" is now open. Complete it and share your feedback!`
        : `Recruitment "${c.title || '...'}" is now open. Apply now!`);
    host.innerHTML = `<div class="tg-preview-bubble">
        <strong>${isSurvey ? 'Survey' : 'Recruitment'} · ${esc(c.title || '...')}</strong>
        <p>${esc(body)}</p>
        <div class="tg-preview-buttons"><span class="tg-preview-btn">${isSurvey ? 'Take survey' : 'Apply now'}</span></div>
    </div>`;
}

function renderApplicationEditorSummaryTab() {
    const e = applicationEditor;
    if (!e || e.isNew) {
        return '<div class="application-editor-section"><p class="muted">Save the recruitment or survey first; the response summary will appear here.</p></div>';
    }
    if (e.summaryLoading) {
        return '<div class="application-editor-section"><p class="muted">Loading summary…</p></div>';
    }
    const s = e.summary;
    if (!s) return '<div class="application-editor-section"><p class="muted">Summary has not been loaded yet.</p></div>';

    const stat = (label, value) => `<div class="summary-stat"><span>${esc(label)}</span><strong>${esc(String(value ?? 0))}</strong></div>`;
    const questionCards = (s.questions || []).map(q => {
        const type = String(q.questionType || '').toLowerCase();
        let body = '';
        if (Array.isArray(q.distribution) && q.distribution.length) {
            body += q.distribution.map(item => {
                const width = Math.max(0, Math.min(100, Number(item.percent || 0)));
                return `<div class="summary-bar-row">
                    <div class="summary-bar-label"><span>${esc(item.label || item.value)}</span><strong>${item.count} · ${Number(item.percent || 0).toFixed(1)}%</strong></div>
                    <div class="summary-bar"><i style="width:${width}%"></i></div>
                </div>`;
            }).join('');
        }
        if (q.average !== null && q.average !== undefined) {
            body += `<p class="summary-average">Average rating: <strong>${Number(q.average).toFixed(2)}</strong></p>`;
        }
        if (q.number) {
            const n = q.number;
            body += `<div class="summary-stats">
                ${stat('Answers', n.count)}
                ${stat('Minimum', n.min ?? '—')}
                ${stat('Maximum', n.max ?? '—')}
                ${stat('Average', n.average !== null && n.average !== undefined ? Number(n.average).toFixed(2) : '—')}
                ${stat('Median', n.median !== null && n.median !== undefined ? Number(n.median).toFixed(2) : '—')}
            </div>`;
        }
        if (q.text) {
            body += `<p class="hint">Total text answers: ${q.text.count}. Showing the latest ${Math.min(50, (q.text.responses || []).length)}.</p>`;
            body += (q.text.responses || []).length
                ? `<div class="summary-text-feed">${q.text.responses.map(item => `<div class="application-answer">
                    <strong>${esc(item.telegramUsername || item.username || `TG ${item.telegramId}`)} · ${fmtTimestamp(item.submittedAt)}</strong>
                    <span>${esc(item.value)}</span>
                </div>`).join('')}</div>`
                : '<p class="muted">No text answers yet.</p>';
        }
        if (!body) body = '<p class="muted">No answers to this question yet.</p>';
        return `<div class="summary-question-card">
            <h4>${esc(q.title)} <span class="muted">· ${esc(questionTypeLabel(type))}${q.isActive ? '' : ' · hidden'}</span></h4>
            ${body}
        </div>`;
    }).join('') || '<p class="muted">This recruitment or survey has no questions.</p>';

    return `<div class="application-editor-section">
        <div class="summary-stats summary-stats-main">
            ${stat('Total responses', s.totalResponses)}
            ${stat('Pending', s.pendingCount)}
            ${stat('In review', s.inReviewCount)}
            ${stat('Approved', s.approvedCount)}
            ${stat('Rejected', s.rejectedCount)}
            ${stat('Completed', s.completedCount)}
            ${stat('Withdrawn', s.withdrawnCount)}
        </div>
        <p class="hint">Last response: ${s.lastResponseAt ? fmtTimestamp(s.lastResponseAt) : '—'}. Withdrawn applications are excluded from per-question analytics.</p>
        ${questionCards}
    </div>`;
}

function renderApplicationEditorResponsesTab() {
    const e = applicationEditor;
    if (!e || e.isNew) {
        return '<div class="application-editor-section"><p class="muted">Save the recruitment or survey first; responses will appear here.</p></div>';
    }
    if (e.selectedApplication) {
        return renderEditorApplicationDetails(e.selectedApplication);
    }
    const isSummary = e.responseView !== 'table';
    const toolbar = `<div class="application-modal-actions">
        <button type="button" class="btn ${isSummary ? 'btn-primary' : ''}" data-action="application-response-view" data-view="summary">Summary</button>
        <button type="button" class="btn ${isSummary ? '' : 'btn-primary'}" data-action="application-response-view" data-view="table">Response table</button>
        <button type="button" class="btn" data-action="export-editor-csv">Export CSV</button>
    </div>`;
    if (isSummary) return `${toolbar}${renderApplicationEditorSummaryTab()}`;

    const data = e.responses;
    if (!data) return `${toolbar}<div class="application-editor-section"><p class="muted">Loading responses…</p></div>`;
    const items = data.items || [];
    const rows = items.length ? items.map(a => `<tr>
        <td>${a.id}</td>
        <td><strong>${esc(a.telegramUsername || a.username || `TG ${a.telegramId}`)}</strong>
            <div class="muted">TG ${esc(a.telegramId)}${a.userId ? ` · player #${esc(a.userId)} ${esc(a.username || '')}` : ''}</div></td>
        <td>${applicationStatusBadge(a.status)}</td>
        <td>${fmtTimestamp(a.createdAt)}</td>
        <td>${a.reviewedAt ? fmtTimestamp(a.reviewedAt) : '—'}</td>
        <td><button class="btn btn-sm" data-action="editor-open-application" data-id="${a.id}">Open</button></td>
    </tr>`).join('') : '<tr><td colspan="6" class="muted">No responses found.</td></tr>';
    return `<div class="application-editor-section">
        ${toolbar}
        <div class="section-toolbar">
            <div class="filter-group">
                <input id="editor-responses-query" type="search" value="${esc(e.responsesQuery || '')}" placeholder="Search by Telegram, player or title">
                <select id="editor-responses-status">
                    <option value="">All statuses</option>
                    ${['pending', 'in_review', 'approved', 'rejected', 'completed', 'withdrawn'].map(st =>
                        `<option value="${st}" ${e.responsesStatus === st ? 'selected' : ''}>${esc(applicationStatusLabel(st))}</option>`).join('')}
                </select>
                <button class="btn" data-action="editor-apply-response-filter">Apply</button>
            </div>
            <span class="muted">Page ${e.responsesPage || 1} of ${Math.max(e.responsesTotalPages || 0, 1)}</span>
        </div>
        <div class="table-card">
            <table>
                <thead><tr><th>ID</th><th>Player / Telegram</th><th>Status</th><th>Created</th><th>Reviewed</th><th></th></tr></thead>
                <tbody>${rows}</tbody>
            </table>
        </div>
        <div class="btn-group">
            <button class="btn btn-sm" data-action="editor-responses-page" data-page="${(e.responsesPage || 1) - 1}" ${(e.responsesPage || 1) <= 1 ? 'disabled' : ''}>← Previous</button>
            <button class="btn btn-sm" data-action="editor-responses-page" data-page="${(e.responsesPage || 1) + 1}" ${(e.responsesTotalPages || 0) === 0 || (e.responsesPage || 1) >= e.responsesTotalPages ? 'disabled' : ''}>Next →</button>
        </div>
    </div>`;
}

function renderEditorApplicationDetails(a) {
    const answers = (a.answers || []).map(ans => `<div class="application-answer">
        <strong>${esc(ans.questionTitle)}</strong>
        <span>${esc(ans.answerText || '—')}</span>
    </div>`).join('') || '<p class="muted">No answers.</p>';
    const isSurvey = String(applicationEditor?.campaign?.kind || '').toLowerCase() === 'survey';
    const active = !isSurvey && (a.status === 'pending' || a.status === 'in_review');
    const manage = can('applications.manage');
    return `<div class="application-editor-section">
        <div class="application-modal-actions">
            <button class="btn" data-action="editor-close-application">← Back to responses</button>
        </div>
        <h3>${isSurvey ? 'Survey response' : 'Application'} #${a.id}</h3>
        <div class="detail-grid">
            <div><span class="detail-label">${isSurvey ? 'Survey' : 'Recruitment'}</span>${esc(a.campaignTitle)}</div>
            <div><span class="detail-label">Status</span>${applicationStatusBadge(a.status)}</div>
            <div><span class="detail-label">Telegram</span>${esc(a.telegramUsername || '—')} · ${esc(a.telegramId)}</div>
            <div><span class="detail-label">Linked account</span>${a.userId ? `#${esc(a.userId)} ${esc(a.username || '')}` : '—'}</div>
            <div><span class="detail-label">Created</span>${fmtTimestamp(a.createdAt)}</div>
            <div><span class="detail-label">Reviewed</span>${a.reviewedAt ? `${fmtTimestamp(a.reviewedAt)} · ${esc(a.reviewedBy || '—')}` : '—'}</div>
        </div>
        <h4>${isSurvey ? 'Survey answers' : 'Application answers'}</h4>
        <div class="application-answers">${answers}</div>
        <div class="form-group"><label for="application-admin-note">Admin note (internal, up to 4000 characters)</label>
            <textarea id="application-admin-note" rows="3" maxlength="4000" ${manage ? '' : 'disabled'}>${esc(a.adminNote || '')}</textarea>
        </div>
        ${active ? `<div class="form-group"><label for="application-decision-comment">Decision comment (sent to the player)</label>
            <textarea id="application-decision-comment" rows="3" maxlength="4000">${esc(a.decisionComment || '')}</textarea>
        </div>` : `<p class="hint">${isSurvey ? 'Surveys are not moderated.' : `Decision comment: ${esc(a.decisionComment || '—')}`}</p>`}
        <div class="application-modal-actions">
            ${manage ? `<button class="btn" data-action="save-application-note" data-id="${a.id}">Save note</button>` : ''}
            ${manage && active ? `<button class="btn" data-action="review-application" data-id="${a.id}">Move to review</button>` : ''}
            ${manage && active ? `<button class="btn btn-primary" data-action="decide-application" data-id="${a.id}" data-decision="approved">Approve</button>` : ''}
            ${manage && active ? `<button class="btn btn-danger" data-action="decide-application" data-id="${a.id}" data-decision="rejected">Reject</button>` : ''}
        </div>
    </div>`;
}

function renderApplicationEditor() {
    const e = applicationEditor;
    if (!e) return;
    syncApplicationEditorLegacyState();
    const c = e.campaign;
    const tabs = [
        ['settings', 'Settings'],
        ['questions', 'Questions'],
        ['announcements', 'Announcements'],
        ['responses', 'Responses & Summary']
    ];
    const tabsHtml = tabs.map(([id, label]) =>
        `<button type="button" class="editor-tab ${e.activeTab === id ? 'active' : ''}" data-action="application-editor-tab" data-tab="${id}">${label}</button>`
    ).join('');
    let content = '';
    if (e.activeTab === 'questions') {
        content = renderApplicationEditorQuestionsTab();
    } else if (e.activeTab === 'announcements') {
        content = renderApplicationEditorAnnouncementsTab(c);
    } else if (e.activeTab === 'responses') {
        content = renderApplicationEditorResponsesTab();
    } else {
        content = renderApplicationEditorSettingsTab(c);
    }
    showModal(`<div class="wide-dialog application-editor-dialog">
        <div class="application-editor-header">
            <div>
                <h3>${e.isNew ? (String(c.kind).toLowerCase() === 'survey' ? 'New survey' : 'New recruitment') : `${applicationKindLabel(c.kind)} #${e.id}`} ${applicationKindBadge(c.kind)}</h3>
                <p class="muted">${esc(c.title || 'Untitled')}</p>
            </div>
            <button type="button" class="btn btn-sm" data-action="close-modal">Close</button>
        </div>
        <div class="editor-tabs application-editor-tabs">${tabsHtml}</div>
        <div class="application-editor-notice-host">${applicationEditorNoticeMarkup()}</div>
        <div id="application-editor-content">${content}</div>
    </div>`);
    if (e.activeTab === 'questions') {
        renderQuestionOptionsList();
        updateQuestionConfigFields();
    }
    if (e.activeTab === 'announcements') {
        renderCampaignAnnouncementChats(Array.from(e.selectedChatIds));
        renderCampaignAnnouncementPreview();
    }
}

async function switchApplicationEditorTab(tab) {
    if (!applicationEditor || !['settings', 'questions', 'announcements', 'responses'].includes(tab)) return;
    try {
        collectApplicationEditorSettings();
    } catch (e) {
        toast('error', e.message);
        return;
    }
    applicationEditor.activeTab = tab;
    applicationEditor.selectedApplication = null;
    renderApplicationEditor();
    if (tab === 'responses' && !applicationEditor.isNew) {
        await refreshApplicationEditorResponses();
    }
}

async function saveApplicationCampaignEditor() {
    if (!applicationEditor || !can('applications.manage')) return;
    try {
        collectApplicationEditorSettings();
        const e = applicationEditor;
        const wasNew = e.isNew;
        const c = e.campaign;
        const isSurvey = String(c.kind || '').toLowerCase() === 'survey';
        const title = String(c.title || '').trim();
        const body = {
            slug: String(c.slug || '').trim() || transliterateSlug(title),
            title,
            description: c.description || null,
            status: c.status || 'draft',
            kind: c.kind || 'recruitment',
            grantsAccess: isSurvey ? false : !!c.grantsAccess,
            permissions: isSurvey ? [] : (Array.isArray(c.permissions) ? c.permissions : []),
            requireLinkedAccount: !!c.requireLinkedAccount,
            maxApproved: isSurvey ? null : c.maxApproved,
            allowResubmitAfterReject: isSurvey ? false : !!c.allowResubmitAfterReject,
            resubmitCooldownHours: isSurvey ? 0 : (Number(c.resubmitCooldownHours) || 0),
            welcomeMessage: c.welcomeMessage || null,
            approvedMessage: isSurvey ? null : (c.approvedMessage || null),
            rejectedMessage: isSurvey ? null : (c.rejectedMessage || null),
            completionMessage: c.completionMessage || null,
            announceOnOpen: !!c.announceOnOpen,
            announcementChatIds: Array.from(e.selectedChatIds || []),
            announcementText: c.announcementText || null,
            startsAt: c.startsAt || null,
            endsAt: c.endsAt || null
        };
        const saved = await api(`/admin/applications/campaigns${e.id ? `/${e.id}` : ''}`, {
            method: e.id ? 'PUT' : 'POST',
            body: JSON.stringify(body)
        });
        e.id = saved.id;
        e.isNew = false;
        e.campaign = saved;
        e.questions = saved.questions || e.questions || [];
        e.selectedChatIds = new Set((saved.announcementChatIds || []).map(Number));
        e.summary = null;
        e.responses = null;
        e.notice = { type: 'success', text: wasNew ? 'Created.' : 'Settings saved.' };
        syncApplicationEditorLegacyState();
        renderApplicationEditor();
        await loadApplicationCampaigns();
    } catch (err) {
        setApplicationEditorNotice('error', err.message);
    }
}

async function switchApplicationResponseView(view) {
    if (!applicationEditor || !['summary', 'table'].includes(view)) return;
    applicationEditor.responseView = view;
    applicationEditor.selectedApplication = null;
    if (view === 'summary') applicationEditor.summary = null;
    else applicationEditor.responses = null;
    renderApplicationEditor();
    await refreshApplicationEditorResponses();
}

async function refreshApplicationEditorResponses() {
    const e = applicationEditor;
    if (!e || e.isNew) return;
    if (e.responseView === 'summary') {
        e.summaryLoading = true;
        renderApplicationEditor();
        try {
            const summary = await api(`/admin/applications/campaigns/${e.id}/summary?textLimit=50`);
            if (applicationEditor !== e) return;
            e.summary = summary;
        } catch (err) {
            setApplicationEditorNotice('error', err.message);
        } finally {
            e.summaryLoading = false;
            if (applicationEditor === e) renderApplicationEditor();
        }
        return;
    }
    await loadEditorResponses();
}

async function loadEditorResponses() {
    const e = applicationEditor;
    if (!e || e.isNew || e.responseView !== 'table') return;
    const params = new URLSearchParams({
        campaignId: String(e.id),
        page: String(e.responsesPage || 1),
        pageSize: String(applicationsPageSize)
    });
    if (e.responsesStatus) params.set('status', e.responsesStatus);
    if (e.responsesQuery) params.set('query', e.responsesQuery);
    try {
        const data = await api(`/admin/applications/applications?${params}`);
        if (applicationEditor !== e) return;
        e.responses = data;
        e.responsesPage = data?.page || 1;
        e.responsesTotalPages = data?.totalPages || 0;
        renderApplicationEditor();
    } catch (err) {
        setApplicationEditorNotice('error', err.message);
    }
}

async function applyEditorResponseFilter() {
    if (!applicationEditor) return;
    applicationEditor.responsesQuery = document.getElementById('editor-responses-query')?.value.trim() || '';
    applicationEditor.responsesStatus = document.getElementById('editor-responses-status')?.value || '';
    applicationEditor.responsesPage = 1;
    await loadEditorResponses();
}

async function openEditorApplication(id) {
    if (!applicationEditor) return;
    try {
        const details = await api(`/admin/applications/applications/${id}`);
        if (!applicationEditor) return;
        applicationEditor.selectedApplication = details;
        renderApplicationEditor();
    } catch (e) {
        setApplicationEditorNotice('error', e.message);
    }
}

function closeEditorApplication() {
    if (!applicationEditor) return;
    applicationEditor.selectedApplication = null;
    renderApplicationEditor();
}

async function reloadApplicationEditorCampaign(notice = null) {
    if (!applicationEditor?.id) return;
    const campaign = await api(`/admin/applications/campaigns/${applicationEditor.id}`);
    applicationEditor.campaign = campaign;
    applicationEditor.questions = campaign.questions || [];
    applicationEditor.editingQuestionId = null;
    if (notice) applicationEditor.notice = notice;
    renderApplicationEditor();
}

async function exportEditorCampaignCsv() {
    if (!applicationEditor?.id) return;
    const params = new URLSearchParams({ campaignId: String(applicationEditor.id) });
    if (applicationEditor.responsesStatus) params.set('status', applicationEditor.responsesStatus);
    if (applicationEditor.responsesQuery) params.set('query', applicationEditor.responsesQuery);
    try {
        const blob = await apiBlob(`/admin/applications/applications/export?${params}`);
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = `responses-${applicationEditor.id}-${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-')}.csv`;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (e) {
        setApplicationEditorNotice('error', e.message);
    }
}

async function showApplicationCampaignModal(id) {
    let c = null;
    if (id) {
        try {
            c = await api(`/admin/applications/campaigns/${id}`);
        } catch (e) {
            toast('error', e.message);
            return;
        }
    }
    if (can('applications.manage')) {
        try {
            const chats = await api('/admin/applications/announcement-chats');
            applicationAnnouncementChats = Array.isArray(chats) ? chats : [];
        } catch (e) {
            applicationAnnouncementChats = [];
            console.warn('Failed to load announcement chats:', e);
        }
    } else {
        applicationAnnouncementChats = [];
    }
    c = c || {
        slug: '', title: '', description: '', status: 'draft', grantsAccess: false,
        requireLinkedAccount: false, maxApproved: null, allowResubmitAfterReject: false,
        resubmitCooldownHours: 0, welcomeMessage: '', approvedMessage: '', rejectedMessage: '',
        announceOnOpen: false, announcementChatIds: [], announcementText: '',
        startsAt: null, endsAt: null
    };
    campaignModalIsNew = !id;
    campaignSlugTouched = !!id;
    const manage = can('applications.manage');
    const defaultAnnouncement = `Открыт набор «${c.title || '...'}». Подавай заявку!`;

    showModal(`
        <div class="wide-dialog">
        <h3>${id ? `Набор #${id}` : 'Новый набор'}</h3>
        <div class="question-editor-grid">
            <div class="form-group full"><label for="campaign-title">Название</label><input id="campaign-title" value="${esc(c.title)}" maxlength="200" placeholder="Бета-набор"></div>
            <div class="form-group full compact-field"><label for="campaign-slug">Технический идентификатор</label><input id="campaign-slug" value="${esc(c.slug)}" maxlength="80" placeholder="beta-2026"><small class="hint">Генерируется из названия при создании, можно поправить вручную.</small></div>
            <div class="form-group"><label for="campaign-status">Статус</label>
                <select id="campaign-status">${campaignStatusOptions(c.status)}</select>
            </div>
            <div class="form-group"><label for="campaign-max-approved">Макс. одобренных (пусто = без ограничений)</label><input id="campaign-max-approved" type="number" min="1" value="${c.maxApproved ?? ''}"></div>
            <div class="form-group"><label for="campaign-cooldown">Пауза повторной подачи (часы)</label><input id="campaign-cooldown" type="number" min="0" value="${c.resubmitCooldownHours ?? 0}"></div>
            <div class="form-group"><label for="campaign-starts">Начало приёма</label><input id="campaign-starts" type="datetime-local" value="${toDateTimeLocal(c.startsAt)}"></div>
            <div class="form-group"><label for="campaign-ends">Конец приёма</label><input id="campaign-ends" type="datetime-local" value="${toDateTimeLocal(c.endsAt)}"></div>
            <div class="form-group full"><label for="campaign-description">Описание</label><textarea id="campaign-description" rows="3">${esc(c.description || '')}</textarea></div>
        </div>
        <div class="settings-checks">
            <label class="check-inline"><input type="checkbox" id="campaign-grants" ${c.grantsAccess ? 'checked' : ''}> Даёт доступ</label>
            <label class="check-inline"><input type="checkbox" id="campaign-linked" ${c.requireLinkedAccount ? 'checked' : ''}> Только с привязанным аккаунтом</label>
            <label class="check-inline"><input type="checkbox" id="campaign-resubmit" ${c.allowResubmitAfterReject ? 'checked' : ''}> Разрешить подать заново после отказа</label>
        </div>
        <div class="question-editor">
            <div class="question-editor-grid">
                <div class="form-group full"><label for="campaign-welcome">Приветственное сообщение</label><textarea id="campaign-welcome" rows="2">${esc(c.welcomeMessage || '')}</textarea></div>
                <div class="form-group"><label for="campaign-approved-message">Сообщение при одобрении</label><textarea id="campaign-approved-message" rows="2">${esc(c.approvedMessage || '')}</textarea></div>
                <div class="form-group"><label for="campaign-rejected-message">Сообщение при отказе</label><textarea id="campaign-rejected-message" rows="2">${esc(c.rejectedMessage || '')}</textarea></div>
            </div>
        </div>
        ${manage ? `<div class="question-editor campaign-announcement-section">
            <h4>Анонс в Telegram-чаты</h4>
            <p class="hint">Выберите чаты для анонса. Если при открытии набора чаты не выбраны, анонс уйдёт во все доступные чаты бота.</p>
            <div id="campaign-announcement-chats" class="announcement-chat-list"></div>
            <div class="announcement-chat-add">
                <div class="form-group"><label for="campaign-announcement-chat-id">ID чата</label><input id="campaign-announcement-chat-id" type="text" placeholder="-1001234567890"></div>
                <div class="form-group"><label for="campaign-announcement-thread-id">Тема (thread ID, необязательно)</label><input id="campaign-announcement-thread-id" type="number" min="1" placeholder="42"></div>
                <button type="button" class="btn" data-action="add-announcement-chat">Добавить чат</button>
            </div>
            <div class="form-group"><label for="campaign-announcement-text">Текст анонса (до 3500 символов)</label><textarea id="campaign-announcement-text" rows="3" maxlength="3500" placeholder="${esc(defaultAnnouncement)}">${esc(c.announcementText || '')}</textarea></div>
            <div class="settings-checks">
                <label class="check-inline"><input type="checkbox" id="campaign-announce-on-open" ${c.announceOnOpen ? 'checked' : ''}> Отправлять анонс при открытии набора</label>
            </div>
            <div class="downloads-settings-actions">
                <button type="button" class="btn" data-action="send-campaign-announcement" data-id="${id || ''}" ${id ? '' : 'disabled title="Сначала сохраните набор"'}>Отправить анонс в выбранные чаты</button>
            </div>
        </div>` : ''}
        <div class="btn-group">
            ${manage ? `<button class="btn btn-primary" data-action="save-application-campaign" data-id="${id || ''}">Сохранить</button>` : ''}
            <button class="btn" data-action="close-modal">Отмена</button>
        </div>
        </div>
    `);
    renderCampaignAnnouncementChats(c.announcementChatIds || []);
}

async function saveApplicationCampaign(id) {
    try {
        const title = val('campaign-title');
        const body = {
            slug: val('campaign-slug') || transliterateSlug(title),
            title,
            description: val('campaign-description') || null,
            status: val('campaign-status') || 'draft',
            grantsAccess: !!document.getElementById('campaign-grants')?.checked,
            requireLinkedAccount: !!document.getElementById('campaign-linked')?.checked,
            maxApproved: optionalNumber('campaign-max-approved'),
            allowResubmitAfterReject: !!document.getElementById('campaign-resubmit')?.checked,
            resubmitCooldownHours: optionalNumber('campaign-cooldown') ?? 0,
            welcomeMessage: val('campaign-welcome') || null,
            approvedMessage: val('campaign-approved-message') || null,
            rejectedMessage: val('campaign-rejected-message') || null,
            announceOnOpen: !!document.getElementById('campaign-announce-on-open')?.checked,
            announcementChatIds: selectedCampaignAnnouncementChatIds(),
            announcementText: val('campaign-announcement-text') || null,
            startsAt: parseDateTimeInput('campaign-starts'),
            endsAt: parseDateTimeInput('campaign-ends')
        };
        await api(`/admin/applications/campaigns${id ? `/${id}` : ''}`, {
            method: id ? 'PUT' : 'POST',
            body: JSON.stringify(body)
        });
        closeModal();
        toast('success', id ? 'Набор сохранён.' : 'Набор создан.');
        await loadApplicationCampaigns();
    } catch (e) {
        toast('error', e.message);
    }
}

async function deleteApplicationCampaign(id) {
    if (!confirm(`Delete recruitment/survey #${id}? All applications or survey responses, answers and permissions granted by this recruitment will be removed/revoked permanently.`)) return;
    try {
        await api(`/admin/applications/campaigns/${id}`, { method: 'DELETE' });
        toast('success', 'Recruitment deleted.');
        await loadApplicationCampaigns();
    } catch (e) {
        toast('error', e.message);
    }
}

async function cloneApplicationCampaign(id) {
    try {
        await api(`/admin/applications/campaigns/${id}/clone`, { method: 'POST' });
        toast('success', 'Recruitment cloned as a draft.');
        await loadApplicationCampaigns();
    } catch (e) {
        toast('error', e.message);
    }
}

function showCampaignStatusModal(id) {
    const c = applicationCampaigns.find(item => item.id === Number(id));
    if (!c) return;
    showModal(`
        <h3>Статус набора — ${esc(c.title)}</h3>
        <div class="form-group"><label for="campaign-new-status">Статус</label>
            <select id="campaign-new-status">${campaignStatusOptions(c.status)}</select>
        </div>
        <p class="hint">В архиве набор доступен только для чтения. Для открытия нужен хотя бы один активный вопрос.</p>
        <div class="btn-group">
            <button class="btn btn-primary" data-action="save-campaign-status" data-id="${c.id}">Сохранить статус</button>
            <button class="btn" data-action="close-modal">Отмена</button>
        </div>
    `);
}

async function saveCampaignStatus(id) {
    try {
        await api(`/admin/applications/campaigns/${id}/status`, {
            method: 'POST',
            body: JSON.stringify({ status: val('campaign-new-status') })
        });
        closeModal();
        toast('success', 'Статус набора обновлён.');
        await loadApplicationCampaigns();
    } catch (e) {
        toast('error', e.message);
    }
}

async function manageApplicationQuestions(campaignId, notice = null) {
    try {
        currentQuestionsCampaign = await api(`/admin/applications/campaigns/${campaignId}`);
        currentQuestions = currentQuestionsCampaign.questions || [];
        editingQuestionId = null;
        questionsModalNotice = notice;
        renderQuestionsModal();
    } catch (e) {
        setQuestionsModalNotice('error', e.message);
    }
}

function questionsNoticeMarkup() {
    if (!questionsModalNotice) return '';
    const type = questionsModalNotice.type || 'info';
    return `<div id="questions-modal-notice" class="modal-notice modal-notice-${esc(type)}" role="alert">${esc(questionsModalNotice.text)}</div>`;
}

function setQuestionsModalNotice(type, text) {
    questionsModalNotice = text ? { type, text } : null;
    const host = document.querySelector('#modal-body .wide-dialog');
    if (!host) {
        if (text && type === 'error') toast('error', text);
        return;
    }

    let el = document.getElementById('questions-modal-notice');
    if (!questionsModalNotice) {
        if (el) el.remove();
        return;
    }
    if (!el) {
        el = document.createElement('div');
        el.id = 'questions-modal-notice';
        el.setAttribute('role', 'alert');
        host.insertBefore(el, host.firstChild);
    }
    el.className = `modal-notice modal-notice-${questionsModalNotice.type}`;
    el.textContent = questionsModalNotice.text;
}

function renderQuestionsModal() {
    if (!currentQuestionsCampaign) return;
    const c = currentQuestionsCampaign;
    const q = editingQuestionId
        ? currentQuestions.find(item => item.id === Number(editingQuestionId))
        : null;
    const type = q?.questionType || 'text';
    const cfg = q?.config || {};
    questionOptionDraft = (cfg.options || []).map(option => ({
        value: String(option.value ?? ''),
        label: String(option.label ?? option.value ?? '')
    }));
    const canManage = can('applications.manage');
    const list = currentQuestions.length
        ? currentQuestions.map((item, index) => {
            const hasAnswers = !!item.hasAnswers || Number(item.answerCount || 0) > 0;
            const badge = item.isActive
                ? '<span class="question-badge question-badge-active">Активен</span>'
                : `<span class="question-badge question-badge-hidden">${hasAnswers ? 'Скрыт (есть ответы)' : 'Скрыт'}</span>`;
            return `
            <div class="question-card${item.isActive ? '' : ' is-hidden'}">
                <div class="question-card-main">
                    <strong>${index + 1}. ${esc(item.title)} ${badge}</strong>
                    <small>${esc(questionTypeLabel(item.questionType))} · ${item.isRequired ? 'обязательный' : 'необязательный'}${hasAnswers ? ` · ответов: ${Number(item.answerCount || 0) || 'есть'}` : ''}</small>
                </div>
                ${canManage ? `<div class="question-card-actions">
                    <button class="btn btn-sm" data-action="question-move-up" data-index="${index}" ${index === 0 ? 'disabled' : ''}>↑</button>
                    <button class="btn btn-sm" data-action="question-move-down" data-index="${index}" ${index === currentQuestions.length - 1 ? 'disabled' : ''}>↓</button>
                    <button class="btn btn-sm" data-action="edit-application-question" data-id="${item.id}">Редактировать</button>
                    ${item.isActive
                        ? `<button class="btn btn-sm btn-danger" data-action="delete-application-question" data-id="${item.id}" title="${hasAnswers ? 'Будет скрыт: на вопрос уже есть ответы' : ''}">Удалить</button>`
                        : `<button class="btn btn-sm" data-action="restore-application-question" data-id="${item.id}">Вернуть</button>`}
                </div>` : ''}
            </div>`;
        }).join('')
        : '<p class="muted">Вопросов пока нет.</p>';

    const editor = canManage ? `
        <div class="question-editor">
            <h4>${q ? `Редактировать вопрос #${q.id}` : 'Новый вопрос'}</h4>
            <div class="question-templates">
                <span class="muted">Быстрые шаблоны:</span>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="nick">Короткий текст / Ник</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="age">Число / Возраст</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="single">Выбор одного варианта</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="multi">Множественный выбор</button>
                <button type="button" class="btn btn-sm" data-action="question-template" data-template="confirm">Да / Нет</button>
            </div>
            <div class="question-editor-grid">
                <div class="form-group full"><label for="question-title">Текст вопроса</label><input id="question-title" maxlength="300" value="${esc(q?.title || '')}" placeholder="Например, Ник"></div>
                <div class="form-group full"><label for="question-help">Подсказка (необязательно)</label><input id="question-help" maxlength="2000" value="${esc(q?.helpText || '')}" placeholder="Короткое пояснение для игрока"></div>
                <div class="form-group"><label for="question-type">Тип вопроса</label>
                    <select id="question-type">
                        ${['text', 'number', 'single_choice', 'multi_choice', 'confirm'].map(t =>
                            `<option value="${t}" ${type === t ? 'selected' : ''}>${esc(questionTypeLabel(t))}</option>`).join('')}
                    </select>
                </div>
                <div class="form-group check-row"><input type="checkbox" id="question-required" ${q ? (q.isRequired ? 'checked' : '') : 'checked'}><label class="inline" for="question-required">Обязательный вопрос</label></div>
                <div class="form-group check-row"><input type="checkbox" id="question-active" ${q ? (q.isActive ? 'checked' : '') : 'checked'}><label class="inline" for="question-active">Активен</label></div>

                <div class="form-group" data-question-config="text"><label for="question-min-length">Мин. длина</label><input id="question-min-length" type="number" min="0" value="${cfg.minLength ?? 0}"></div>
                <div class="form-group" data-question-config="text"><label for="question-max-length">Макс. длина</label><input id="question-max-length" type="number" min="1" value="${cfg.maxLength ?? 500}"></div>

                <div class="form-group" data-question-config="number"><label for="question-min">Минимум</label><input id="question-min" type="number" step="any" value="${cfg.min ?? ''}"></div>
                <div class="form-group" data-question-config="number"><label for="question-max">Максимум</label><input id="question-max" type="number" step="any" value="${cfg.max ?? ''}"></div>
                <div class="form-group check-row" data-question-config="number"><input type="checkbox" id="question-integer" ${cfg.integerOnly ? 'checked' : ''}><label class="inline" for="question-integer">Только целое число</label></div>

                <div class="form-group full" data-question-config="choice">
                    <div class="question-options-head">
                        <label>Варианты ответа</label>
                        <button type="button" class="btn btn-sm" data-action="add-question-option">+ Добавить вариант</button>
                    </div>
                    <div id="question-options-list" class="question-options-list"></div>
                </div>
                <div class="form-group" data-question-config="multi_choice"><label for="question-min-selected">Минимум выбрать</label><input id="question-min-selected" type="number" min="0" value="${cfg.minSelected ?? 0}"></div>
                <div class="form-group" data-question-config="multi_choice"><label for="question-max-selected">Максимум выбрать</label><input id="question-max-selected" type="number" min="1" value="${cfg.maxSelected ?? ''}"></div>
                <div class="form-group full">
                    <label>Предпросмотр в Telegram</label>
                    <div id="question-preview" class="tg-preview"></div>
                </div>
            </div>
            <div class="btn-group">
                <button class="btn btn-primary" data-action="save-application-question" data-id="${q?.id || ''}">${q ? 'Сохранить вопрос' : 'Добавить вопрос'}</button>
                ${q ? '<button class="btn" data-action="cancel-edit-question">Отменить редактирование</button>' : ''}
            </div>
        </div>` : '';

    showModal(`
        <div class="wide-dialog">
            ${questionsNoticeMarkup()}
            <h3>Вопросы — ${esc(c.title)}</h3>
            <div class="application-modal-actions">
                <button class="btn" data-action="back-to-campaigns">← К наборам</button>
                <span class="muted">${currentQuestions.length} вопр.</span>
            </div>
            ${list}
            ${editor}
        </div>
    `);
    renderQuestionOptionsList();
    updateQuestionConfigFields();
}

function updateQuestionConfigFields() {
    const type = document.getElementById('question-type')?.value || 'text';
    document.querySelectorAll('[data-question-config]').forEach(el => {
        const kinds = el.dataset.questionConfig.split(' ');
        const visible =
            (types => types.includes(type))(kinds) ||
            (type === 'single_choice' || type === 'multi_choice') && kinds.includes('choice');
        el.hidden = !visible;
        el.style.display = visible ? '' : 'none';
    });
    renderQuestionPreview();
}

function editApplicationQuestion(id) {
    if (applicationEditor) {
        applicationEditor.editingQuestionId = Number(id);
        applicationEditor.notice = null;
        renderApplicationEditor();
        return;
    }
    editingQuestionId = Number(id);
    questionsModalNotice = null;
    applicationEditor = null;
    renderQuestionsModal();
}

function nullableNumberValue(id) {
    const raw = val(id);
    if (raw === '') return null;
    const value = Number(raw);
    return Number.isFinite(value) ? value : null;
}

function slugifyOptionValue(label, index, used) {
    let base = transliterateSlug(label).replace(/-/g, '_');
    if (!base) base = `option_${index + 1}`;
    let value = base.slice(0, 80);
    let suffix = 2;
    while (used.has(value)) {
        value = `${base.slice(0, 70)}_${suffix++}`;
    }
    used.add(value);
    return value;
}

function syncQuestionOptionLabelsFromDom() {
    document.querySelectorAll('.question-option-label').forEach(input => {
        const index = Number(input.dataset.optionIndex);
        if (Number.isInteger(index) && questionOptionDraft[index]) {
            questionOptionDraft[index].label = input.value;
        }
    });
}

function renderQuestionOptionsList() {
    const host = document.getElementById('question-options-list');
    if (!host) return;
    if (!questionOptionDraft.length) {
        host.innerHTML = '<p class="muted">No options yet. Click "+ Add option".</p>';
        return;
    }
    host.innerHTML = questionOptionDraft.map((option, index) => `
        <div class="option-row">
            <input type="text" class="question-option-label" data-option-index="${index}" maxlength="200" value="${esc(option.label || '')}" placeholder="Option text ${index + 1}">
            <button type="button" class="btn btn-sm" data-action="question-option-up" data-index="${index}" ${index === 0 ? 'disabled' : ''}>↑</button>
            <button type="button" class="btn btn-sm" data-action="question-option-down" data-index="${index}" ${index === questionOptionDraft.length - 1 ? 'disabled' : ''}>↓</button>
            <button type="button" class="btn btn-sm btn-danger" data-action="question-option-remove" data-index="${index}" title="Remove option">×</button>
        </div>`).join('');
}

function addQuestionOption() {
    syncQuestionOptionLabelsFromDom();
    questionOptionDraft.push({ value: '', label: '' });
    renderQuestionOptionsList();
    renderQuestionPreview();
}

function moveQuestionOption(index, delta) {
    syncQuestionOptionLabelsFromDom();
    const target = index + delta;
    if (target < 0 || target >= questionOptionDraft.length) return;
    const [option] = questionOptionDraft.splice(index, 1);
    questionOptionDraft.splice(target, 0, option);
    renderQuestionOptionsList();
    renderQuestionPreview();
}

function removeQuestionOption(index) {
    syncQuestionOptionLabelsFromDom();
    if (index < 0 || index >= questionOptionDraft.length) return;
    questionOptionDraft.splice(index, 1);
    renderQuestionOptionsList();
    renderQuestionPreview();
}

function questionPreviewHint(type, cfg, required, optionCount) {
    if (type === 'text') {
        const min = Number(cfg.minLength || 0);
        const max = cfg.maxLength === null || cfg.maxLength === undefined ? null : Number(cfg.maxLength);
        if (min > 0 && max !== null) return `Write an answer (${min}–${max} characters).`;
        if (min > 0) return `Write an answer (at least ${min} characters).`;
        if (max !== null) return `Write an answer (up to ${max} characters).`;
        return 'Write an answer.';
    }
    if (type === 'number') {
        const kind = cfg.integerOnly ? 'integer' : 'number';
        const min = cfg.min;
        const max = cfg.max;
        if (min !== null && min !== undefined && max !== null && max !== undefined) {
            return `Enter an ${kind} from ${min} to ${max}.`;
        }
        if (min !== null && min !== undefined) return `Enter an ${kind} not less than ${min}.`;
        if (max !== null && max !== undefined) return `Enter an ${kind} not greater than ${max}.`;
        return `Enter an ${kind}.`;
    }
    if (type === 'single_choice') return 'Choose one option.';
    if (type === 'multi_choice') {
        let min = Number(cfg.minSelected || 0);
        if (required && min < 1) min = 1;
        const max = cfg.maxSelected !== null && cfg.maxSelected !== undefined
            ? Number(cfg.maxSelected)
            : optionCount;
        if (max > 0) return `Select ${min}–${max} options and press "Done".`;
        return 'Select the options and press "Done".';
    }
    if (type === 'confirm') {
        return required ? 'Choose "Yes" to confirm.' : 'Choose "Yes" or "No".';
    }
    if (type === 'rating') {
        const max = Number(cfg.ratingMax || 5) === 10 ? 10 : 5;
        const minLabel = String(cfg.minLabel || 'Poor').trim() || 'Poor';
        const maxLabel = String(cfg.maxLabel || 'Excellent').trim() || 'Excellent';
        return `${minLabel} (1) — ${maxLabel} (${max}). Choose a rating with the buttons below.`;
    }
    return 'Write an answer.';
}

function renderQuestionPreview() {
    const host = document.getElementById('question-preview');
    if (!host) return;
    const title = val('question-title') || 'Question text';
    const help = val('question-help');
    const type = val('question-type') || 'text';
    const required = !!document.getElementById('question-required')?.checked;
    const cfg = {
        minLength: nullableNumberValue('question-min-length') ?? 0,
        maxLength: nullableNumberValue('question-max-length'),
        min: nullableNumberValue('question-min'),
        max: nullableNumberValue('question-max'),
        integerOnly: !!document.getElementById('question-integer')?.checked,
        minSelected: nullableNumberValue('question-min-selected') ?? 0,
        maxSelected: nullableNumberValue('question-max-selected'),
        ratingMax: Number(val('question-rating-max') || 5),
        minLabel: val('question-rating-min-label') || 'Poor',
        maxLabel: val('question-rating-max-label') || 'Excellent'
    };
    const labels = (questionOptionDraft || []).map((option, index) =>
        String(option.label || '').trim() || `Option ${index + 1}`);
    const optionCount = (questionOptionDraft || [])
        .filter(option => String(option.label || '').trim() || String(option.value || '').trim()).length;
    const hint = questionPreviewHint(type, cfg, required, optionCount);
    let buttons = '';
    if (type === 'single_choice') {
        buttons = labels.slice(0, 6).map(label =>
            `<span class="tg-preview-btn">○ ${esc(label)}</span>`).join('');
    } else if (type === 'multi_choice') {
        buttons = labels.slice(0, 6).map(label =>
            `<span class="tg-preview-btn">[ ] ${esc(label)}</span>`).join('') +
            '<span class="tg-preview-btn">Done</span>';
    } else if (type === 'confirm') {
        buttons = '<span class="tg-preview-btn">Yes</span><span class="tg-preview-btn">No</span>';
    } else if (type === 'rating') {
        const max = Number(cfg.ratingMax || 5) === 10 ? 10 : 5;
        buttons = Array.from({ length: max }, (_, index) =>
            `<span class="tg-preview-btn">${index + 1}</span>`).join('');
    }
    if (!required) buttons += '<span class="tg-preview-btn">Skip</span>';
    host.innerHTML = `<div class="tg-preview-bubble">
        <strong>${esc(title)}</strong>
        ${help ? `<p>${esc(help)}</p>` : ''}
        <p class="tg-preview-hint">${esc(hint)}</p>
        ${buttons ? `<div class="tg-preview-buttons">${buttons}</div>` : ''}
    </div>`;
}

function applyQuestionTemplate(name) {
    const template = QUESTION_TEMPLATES[name];
    if (!template) return;
    const setValue = (id, value) => {
        const el = document.getElementById(id);
        if (el) el.value = value ?? '';
    };
    const setChecked = (id, checked) => {
        const el = document.getElementById(id);
        if (el) el.checked = !!checked;
    };
    const config = template.config || {};
    setValue('question-title', template.title || '');
    setValue('question-help', template.help || '');
    setValue('question-type', template.type || 'text');
    setChecked('question-required', template.required !== false);
    setValue('question-min-length', config.minLength ?? 0);
    setValue('question-max-length', config.maxLength ?? 500);
    setValue('question-min', config.min ?? '');
    setValue('question-max', config.max ?? '');
    setChecked('question-integer', !!config.integerOnly);
    setValue('question-min-selected', config.minSelected ?? 0);
    setValue('question-max-selected', config.maxSelected ?? '');
    setValue('question-rating-max', config.max ?? 5);
    setValue('question-rating-min-label', config.minLabel ?? 'Poor');
    setValue('question-rating-max-label', config.maxLabel ?? 'Excellent');
    questionOptionDraft = (config.options || []).map(option => ({
        value: String(option.value ?? ''),
        label: String(option.label ?? option.value ?? '')
    }));
    renderQuestionOptionsList();
    updateQuestionConfigFields();
}

async function saveApplicationQuestion(campaignId, questionId) {
    try {
        syncQuestionOptionLabelsFromDom();
        const type = val('question-type');
        const config = {};
        if (type === 'text') {
            config.minLength = optionalNumber('question-min-length') ?? 0;
            config.maxLength = optionalNumber('question-max-length') ?? 500;
        } else if (type === 'number') {
            config.min = optionalNumber('question-min');
            config.max = optionalNumber('question-max');
            config.integerOnly = !!document.getElementById('question-integer')?.checked;
        } else if (type === 'single_choice' || type === 'multi_choice') {
            const used = new Set();
            const options = questionOptionDraft.map((option, index) => {
                const label = String(option.label || '').trim();
                const existingValue = String(option.value || '').trim();
                if (!label && !existingValue) return null;
                let value = existingValue;
                if (value) used.add(value);
                else value = slugifyOptionValue(label, index, used);
                return { value, label: label || value };
            }).filter(Boolean);
            if (!options.length) throw new Error('Add at least one answer option.');
            config.options = options;
            if (type === 'multi_choice') {
                config.minSelected = optionalNumber('question-min-selected') ?? 0;
                config.maxSelected = optionalNumber('question-max-selected');
            }
        } else if (type === 'rating') {
            config.min = 1;
            config.max = Number(val('question-rating-max') || 5) === 10 ? 10 : 5;
            const minLabel = val('question-rating-min-label').trim();
            const maxLabel = val('question-rating-max-label').trim();
            if (minLabel) config.minLabel = minLabel;
            if (maxLabel) config.maxLabel = maxLabel;
        }

        const body = {
            title: val('question-title'),
            helpText: val('question-help') || null,
            questionType: type,
            isRequired: !!document.getElementById('question-required')?.checked,
            isActive: !!document.getElementById('question-active')?.checked,
            config
        };
        const url = questionId
            ? `/admin/applications/campaigns/${campaignId}/questions/${questionId}`
            : `/admin/applications/campaigns/${campaignId}/questions`;
        await api(url, { method: questionId ? 'PUT' : 'POST', body: JSON.stringify(body) });
        if (applicationEditor) {
            if (applicationEditor.activeTab !== 'questions') {
                applicationEditor.campaign = await api(`/admin/applications/campaigns/${campaignId}`);
                applicationEditor.questions = applicationEditor.campaign.questions || [];
            } else {
                await reloadApplicationEditorCampaign({
                    type: 'success',
                    text: questionId ? 'Question updated.' : 'Question added.'
                });
                return;
            }
        } else {
            await manageApplicationQuestions(campaignId, {
                type: 'success',
                text: questionId ? 'Question updated.' : 'Question added.'
            });
        }
    } catch (e) {
        if (applicationEditor) setApplicationEditorNotice('error', e.message);
        else setQuestionsModalNotice('error', e.message);
    }
}

async function deleteApplicationQuestion(campaignId, questionId) {
    if (!confirm(`Delete question #${questionId}? If it already has answers, it will be hidden and the answers will be preserved.`)) return;
    try {
        const result = await api(`/admin/applications/campaigns/${campaignId}/questions/${questionId}`, { method: 'DELETE' });
        const deactivated = !!(result && (result.deactivated || result.hasAnswers));
        const notice = deactivated
            ? { type: 'info', text: 'This question already has answers, so it was hidden and will no longer be shown to players. Answers are preserved.' }
            : { type: 'success', text: 'Question deleted.' };
        if (applicationEditor) {
            await reloadApplicationEditorCampaign(notice);
        } else {
            questionsModalNotice = notice;
            renderQuestionsModal();
            await manageApplicationQuestions(campaignId, notice);
        }
    } catch (e) {
        if (applicationEditor) setApplicationEditorNotice('error', e.message);
        else setQuestionsModalNotice('error', e.message);
    }
}

async function restoreApplicationQuestion(campaignId, questionId) {
    try {
        await api(`/admin/applications/campaigns/${campaignId}/questions/${questionId}/restore`, { method: 'POST' });
        if (applicationEditor) {
            await reloadApplicationEditorCampaign({
                type: 'success',
                text: 'Question is active again.'
            });
        } else {
            await manageApplicationQuestions(campaignId, {
                type: 'success',
                text: 'Question is active again.'
            });
        }
    } catch (e) {
        if (applicationEditor) setApplicationEditorNotice('error', e.message);
        else setQuestionsModalNotice('error', e.message);
    }
}

async function moveApplicationQuestion(campaignId, index, delta) {
    const target = index + delta;
    if (target < 0 || target >= currentQuestions.length) return;
    const reordered = currentQuestions.slice();
    const [item] = reordered.splice(index, 1);
    reordered.splice(target, 0, item);
    try {
        await api(`/admin/applications/campaigns/${campaignId}/questions/reorder`, {
            method: 'POST',
            body: JSON.stringify({ questionIds: reordered.map(q => q.id) })
        });
        if (applicationEditor) {
            await reloadApplicationEditorCampaign();
        } else {
            await manageApplicationQuestions(campaignId);
        }
    } catch (e) {
        if (applicationEditor) setApplicationEditorNotice('error', e.message);
        else setQuestionsModalNotice('error', e.message);
    }
}

async function loadApplicationSubmissions(resetPage = false) {
    if (resetPage) applicationsPage = 1;
    const tbody = document.querySelector('#applications-table tbody');
    if (tbody) tbody.innerHTML = '<tr><td colspan="7" class="muted">Loading…</td></tr>';
    const params = new URLSearchParams({
        page: String(applicationsPage),
        pageSize: String(applicationsPageSize)
    });
    if (applicationsCampaignId) params.set('campaignId', applicationsCampaignId);
    if (applicationsStatus) params.set('status', applicationsStatus);
    if (applicationsQuery) params.set('query', applicationsQuery);

    try {
        const data = await api(`/admin/applications/applications?${params}`);
        renderApplicationSubmissions(data);
    } catch (e) {
        if (tbody) tbody.innerHTML = `<tr><td colspan="7" class="muted">${esc(e.message)}</td></tr>`;
        toast('error', e.message);
    }
}

function renderApplicationSubmissions(data) {
    const items = data?.items || [];
    applicationsPage = data?.page || 1;
    applicationsTotalPages = data?.totalPages || 0;
    const tbody = document.querySelector('#applications-table tbody');
    if (tbody) {
        tbody.innerHTML = items.length ? items.map(a => `<tr>
            <td>${a.id}</td>
            <td><strong>${esc(a.telegramUsername || a.username || `TG ${a.telegramId}`)}</strong>
                <div class="muted">TG ${esc(a.telegramId)}${a.userId ? ` · player #${esc(a.userId)} ${esc(a.username || '')}` : ''}</div></td>
            <td><strong>${esc(a.campaignTitle)}</strong><div class="muted">${esc(applicationKindLabel(a.campaignKind))}</div></td>
            <td>${applicationStatusBadge(a.status)}</td>
            <td>${fmtTimestamp(a.createdAt)}</td>
            <td>${a.reviewedAt ? `${fmtTimestamp(a.reviewedAt)}${a.reviewedBy ? ` · ${esc(a.reviewedBy)}` : ''}` : '—'}</td>
            <td><button class="btn btn-sm" data-action="view-application" data-id="${a.id}">Open</button></td>
        </tr>`).join('') : '<tr><td colspan="7" class="muted">No applications or responses found.</td></tr>';
    }
    const info = document.getElementById('applications-page-info');
    if (info) info.textContent = `Page ${applicationsPage} of ${Math.max(applicationsTotalPages, 1)}`;
    const prev = document.getElementById('applications-prev');
    const next = document.getElementById('applications-next');
    if (prev) prev.disabled = applicationsPage <= 1;
    if (next) next.disabled = applicationsTotalPages === 0 || applicationsPage >= applicationsTotalPages;

    if (applicationsTab === 'submissions') {
        // Campaign filter is populated after loading campaigns lazily.
        if (!applicationCampaigns.length) {
            loadApplicationCampaigns().catch(() => {});
        }
    }
}

async function viewApplication(id) {
    try {
        const a = await api(`/admin/applications/applications/${id}`);
        const isSurvey = String(a.campaignKind || '').toLowerCase() === 'survey';
        const answers = (a.answers || []).map(ans => `
            <div class="application-answer">
                <strong>${esc(ans.questionTitle)}</strong>
                <span>${esc(ans.answerText || '—')}</span>
            </div>`).join('') || '<p class="muted">No answers.</p>';
        const active = !isSurvey && (a.status === 'pending' || a.status === 'in_review');
        const manage = can('applications.manage');

        showModal(`
            <div class="wide-dialog">
                <h3>${isSurvey ? 'Survey response' : 'Application'} #${a.id}</h3>
                <div class="detail-grid">
                    <div><span class="detail-label">${isSurvey ? 'Survey' : 'Campaign'}</span>${esc(a.campaignTitle)}</div>
                    <div><span class="detail-label">Status</span>${applicationStatusBadge(a.status)}</div>
                    <div><span class="detail-label">Telegram</span>${esc(a.telegramUsername || '—')} · ${esc(a.telegramId)}</div>
                    <div><span class="detail-label">Linked account</span>${a.userId ? `#${esc(a.userId)} ${esc(a.username || '')}` : '—'}</div>
                    <div><span class="detail-label">Created</span>${fmtTimestamp(a.createdAt)}</div>
                    <div><span class="detail-label">Reviewed</span>${a.reviewedAt ? `${fmtTimestamp(a.reviewedAt)} · ${esc(a.reviewedBy || '—')}` : '—'}</div>
                </div>
                <h4>${isSurvey ? 'Survey answers' : 'Application answers'}</h4>
                <div class="application-answers">${answers}</div>
                <div class="form-group"><label for="application-admin-note">Admin note (internal, up to 4000 characters)</label>
                    <textarea id="application-admin-note" rows="3" maxlength="4000" ${manage ? '' : 'disabled'}>${esc(a.adminNote || '')}</textarea>
                </div>
                ${active ? `<div class="form-group"><label for="application-decision-comment">Decision comment (sent to the player)</label>
                    <textarea id="application-decision-comment" rows="3" maxlength="4000">${esc(a.decisionComment || '')}</textarea>
                </div>` : `<p class="hint">${isSurvey ? 'Surveys are not moderated.' : `Decision comment: ${esc(a.decisionComment || '—')}`}</p>`}
                <div class="application-modal-actions">
                    ${manage ? `<button class="btn" data-action="save-application-note" data-id="${a.id}">Save note</button>` : ''}
                    ${manage && active ? `<button class="btn" data-action="review-application" data-id="${a.id}">Move to review</button>` : ''}
                    ${manage && active ? `<button class="btn btn-primary" data-action="decide-application" data-id="${a.id}" data-decision="approved">Approve</button>` : ''}
                    ${manage && active ? `<button class="btn btn-danger" data-action="decide-application" data-id="${a.id}" data-decision="rejected">Reject</button>` : ''}
                    <button class="btn" data-action="close-modal">Close</button>
                </div>
            </div>
        `);
    } catch (e) {
        toast('error', e.message);
    }
}

async function saveApplicationNote(id) {
    try {
        await api(`/admin/applications/applications/${id}/note`, {
            method: 'PATCH',
            body: JSON.stringify({ adminNote: document.getElementById('application-admin-note')?.value ?? null })
        });
        toast('success', 'Note saved.');
        if (applicationEditor?.selectedApplication &&
            Number(applicationEditor.selectedApplication.id) === Number(id)) {
            await openEditorApplication(id);
        } else {
            await viewApplication(id);
        }
    } catch (e) {
        toast('error', e.message);
    }
}

async function reviewApplication(id) {
    try {
        await api(`/admin/applications/applications/${id}/review`, {
            method: 'POST',
            body: JSON.stringify({ adminNote: document.getElementById('application-admin-note')?.value ?? null })
        });
        toast('success', 'Application moved to review.');
        if (applicationEditor) {
            applicationEditor.summary = null;
            applicationEditor.responses = null;
            await openEditorApplication(id);
        } else {
            await viewApplication(id);
        }
        if (applicationsTab === 'submissions') await loadApplicationSubmissions();
    } catch (e) {
        toast('error', e.message);
    }
}

async function decideApplication(id, decision) {
    const label = decision === 'approved' ? 'Approve' : 'Reject';
    if (!confirm(`${label} application/response #${id}?`)) return;
    try {
        const result = await api(`/admin/applications/applications/${id}/decision`, {
            method: 'POST',
            body: JSON.stringify({
                decision,
                comment: document.getElementById('application-decision-comment')?.value || null,
                adminNote: document.getElementById('application-admin-note')?.value ?? null
            })
        });
        toast('success', `${decision === 'approved' ? 'Approved' : 'Rejected'}${result.grantId ? ` · grant #${result.grantId}` : ''}`);
        if (applicationEditor) {
            applicationEditor.summary = null;
            applicationEditor.responses = null;
            await openEditorApplication(id);
        } else {
            await viewApplication(id);
        }
        if (applicationsTab === 'submissions') await loadApplicationSubmissions();
        if (applicationsTab === 'access') await loadAccessGate();
    } catch (e) {
        toast('error', e.message);
    }
}

async function exportApplications() {
    const params = new URLSearchParams();
    if (applicationsCampaignId) params.set('campaignId', applicationsCampaignId);
    if (applicationsStatus) params.set('status', applicationsStatus);
    if (applicationsQuery) params.set('query', applicationsQuery);
    try {
        const blob = await apiBlob(`/admin/applications/applications/export?${params}`);
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = `applications-${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-')}.csv`;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (e) {
        toast('error', e.message);
    }
}

async function loadAccessGate() {
    try {
        const settings = await api('/admin/access-gate/settings');
        accessGateCurrentSettings = settings || {};
        const enabled = document.getElementById('access-gate-enabled');
        const message = document.getElementById('access-gate-message');
        const permissionsHost = document.getElementById('access-gate-default-permissions');
        if (enabled) { enabled.checked = !!settings.enabled; enabled.disabled = !isAdmin; }
        if (permissionsHost) {
            permissionsHost.innerHTML = permissionCheckboxesHtml(
                'default',
                settings.defaultPermissions || [],
                !isAdmin
            );
        }
        if (message) { message.value = settings.message || ''; message.disabled = !isAdmin; }
    } catch (e) {
        toast('error', e.message);
    }
}

async function saveAccessGateSettings() {
    if (!isAdmin) {
        toast('error', 'Only administrators can change Access Gate settings.');
        return;
    }
    try {
        await api('/admin/access-gate/settings', {
            method: 'PUT',
            body: JSON.stringify({
                enabled: !!document.getElementById('access-gate-enabled')?.checked,
                protectDownloads: !!accessGateCurrentSettings.protectDownloads,
                protectCleanArchives: !!accessGateCurrentSettings.protectCleanArchives,
                defaultPermissions: selectedPermissions('default'),
                message: document.getElementById('access-gate-message')?.value || ''
            })
        });
        toast('success', 'Access Gate settings saved.');
        await loadAccessGate();
    } catch (e) {
        toast('error', e.message);
    }
}

async function loadAccessGrants(resetPage = false) {
    if (resetPage) accessGrantsPage = 1;
    const params = new URLSearchParams({
        page: String(accessGrantsPage),
        pageSize: String(accessGrantsPageSize)
    });
    if (accessGrantsStatus) params.set('status', accessGrantsStatus);
    if (accessGrantsSource) params.set('sourceType', accessGrantsSource);
    if (accessGrantsQuery) params.set('query', accessGrantsQuery);
    const tbody = document.querySelector('#access-grants-table tbody');
    if (tbody) tbody.innerHTML = '<tr><td colspan="7" class="muted">Loading…</td></tr>';
    try {
        const data = await api(`/admin/access-gate/grants?${params}`);
        renderAccessGrants(data);
    } catch (e) {
        if (tbody) tbody.innerHTML = `<tr><td colspan="7" class="muted">${esc(e.message)}</td></tr>`;
        toast('error', e.message);
    }
}

function renderAccessGrants(data) {
    const items = data?.items || [];
    accessGrantsPage = data?.page || 1;
    accessGrantsTotalPages = data?.totalPages || 0;
    accessGrantsCache = new Map(items.map(g => [g.id, g]));
    const manage = can('applications.manage');
    const tbody = document.querySelector('#access-grants-table tbody');
    if (tbody) {
        tbody.innerHTML = items.length ? items.map(g => {
            const identity = [
                g.userId ? `Player #${g.userId}${g.username ? ` (${g.username})` : ''}` : '',
                g.telegramId ? `TG ${g.telegramId}` : ''
            ].filter(Boolean).join(' · ') || '—';
            const permissionList = (Array.isArray(g.permissions) && g.permissions.length
                ? g.permissions
                : ['all']).map(permissionShortLabel).join(', ');
            const source = g.sourceType === 'campaign'
                ? `campaign${g.campaignId ? ` #${g.campaignId}` : ''}${g.campaignTitle ? ` · ${g.campaignTitle}` : ''}`
                : 'manual';
            const state = g.revokedAt ? 'revoked' : (g.isActive ? 'active' : 'expired');
            const actions = manage ? [
                !g.revokedAt ? `<button class="btn btn-sm" data-action="edit-access-grant" data-id="${g.id}">Edit</button>` : '',
                !g.revokedAt && g.isActive ? `<button class="btn btn-sm btn-danger" data-action="revoke-access-grant" data-id="${g.id}">Revoke</button>` : ''
            ].filter(Boolean).join('') : '';
            return `<tr>
                <td>${g.id}</td>
                <td>${esc(identity)}</td>
                <td>${esc(source)}<div class="muted">${esc(permissionList)}</div></td>
                <td>${esc(g.grantedBy)}</td>
                <td>${g.expiresAt ? fmtTimestamp(g.expiresAt) : 'No expiry (until revoked)'}</td>
                <td>${applicationStatusBadge(state)}</td>
                <td>${actions || '<span class="muted">—</span>'}</td>
            </tr>`;
        }).join('') : '<tr><td colspan="7" class="muted">No grants found.</td></tr>';
    }
    const info = document.getElementById('access-grants-page-info');
    if (info) info.textContent = `Page ${accessGrantsPage} of ${Math.max(accessGrantsTotalPages, 1)}`;
    const prev = document.getElementById('access-grants-prev');
    const next = document.getElementById('access-grants-next');
    if (prev) prev.disabled = accessGrantsPage <= 1;
    if (next) next.disabled = accessGrantsTotalPages === 0 || accessGrantsPage >= accessGrantsTotalPages;
}

function showAccessGrantModal(id) {
    const existing = id ? accessGrantsCache.get(Number(id)) : null;
    showModal(`
        <h3>${existing ? `Grant #${existing.id}` : 'New manual grant'}</h3>
        ${existing ? `
            <p><strong>Player:</strong> ${existing.userId ? `player #${esc(existing.userId)}` : ''}${existing.userId && existing.telegramId ? ' · ' : ''}${existing.telegramId ? `TG ${esc(existing.telegramId)}` : ''}</p>
        ` : `
            <div class="form-group"><label for="grant-telegram">Telegram ID (optional when player ID is provided)</label><input id="grant-telegram" type="number" min="1"></div>
            <div class="form-group"><label for="grant-user">Player ID (optional)</label><input id="grant-user" type="number" min="1"></div>
        `}
        <div class="form-group">
            <label>Access scopes</label>
            <div class="settings-checks scope-checks">
                ${permissionCheckboxesHtml('grant', existing ? existing.permissions : ['all'])}
            </div>
        </div>
        <div class="form-group"><label for="grant-reason">Reason</label><textarea id="grant-reason" rows="3" maxlength="1000">${esc(existing?.reason || '')}</textarea></div>
        <div class="form-group"><label for="grant-expires">Expires (empty = never)</label><input id="grant-expires" type="datetime-local" value="${toDateTimeLocal(existing?.expiresAt)}"></div>
        <div class="btn-group">
            <button class="btn btn-primary" data-action="save-access-grant" data-id="${existing?.id || ''}">Save</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);
}

async function saveAccessGrant(id) {
    try {
        const body = {
            permissions: selectedPermissions('grant'),
            reason: val('grant-reason') || null,
            expiresAt: parseDateTimeInput('grant-expires')
        };
        if (id) {
            await api(`/admin/access-gate/grants/${id}`, {
                method: 'PATCH',
                body: JSON.stringify(body)
            });
        } else {
            body.telegramId = optionalNumber('grant-telegram');
            body.userId = optionalNumber('grant-user');
            await api('/admin/access-gate/grants', {
                method: 'POST',
                body: JSON.stringify(body)
            });
        }
        closeModal();
        toast('success', id ? 'Grant updated.' : 'Grant issued.');
        await loadAccessGrants();
    } catch (e) {
        toast('error', e.message);
    }
}

async function revokeAccessGrant(id) {
    if (!confirm(`Revoke grant #${id}? The player will lose access immediately.`)) return;
    try {
        await api(`/admin/access-gate/grants/${id}/revoke`, {
            method: 'POST',
            body: JSON.stringify({})
        });
        toast('success', 'Grant revoked.');
        await loadAccessGrants();
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- information announcements ----------

const ANNOUNCEMENT_ROLE_OPTIONS = [
    { value: 'user', label: 'Users' },
    { value: 'moderator', label: 'Moderators' },
    { value: 'admin', label: 'Admins' }
];

function normalizeAnnouncementKind(kind) {
    return String(kind || '').toLowerCase() === 'direct' ? 'direct' : 'group';
}

function normalizeAnnouncementRole(role) {
    const key = String(role || '').trim().toLowerCase();
    if (key === 'users' || key === 'user') return 'user';
    if (key === 'moderators' || key === 'moderator') return 'moderator';
    if (key === 'admins' || key === 'admin') return 'admin';
    return key;
}

function announcementRoleLabel(role) {
    const key = normalizeAnnouncementRole(role);
    const option = ANNOUNCEMENT_ROLE_OPTIONS.find(item => item.value === key);
    return option ? option.label : String(role || '');
}

function announcementKindBadge(kind) {
    const normalized = normalizeAnnouncementKind(kind);
    return `<span class="status announcement-kind announcement-kind-${normalized}">${normalized === 'direct' ? 'Direct' : 'Group'}</span>`;
}

function announcementTargetSummary(announcement) {
    const kind = normalizeAnnouncementKind(announcement?.kind);
    if (kind === 'group') {
        const count = Array.isArray(announcement?.chatIds) ? announcement.chatIds.length : 0;
        return count === 0 ? 'No chats' : `${count} chat${count === 1 ? '' : 's'}`;
    }
    const roles = Array.isArray(announcement?.targetRoles)
        ? Array.from(new Set(announcement.targetRoles.map(normalizeAnnouncementRole).filter(Boolean)))
        : [];
    const roleSummary = roles.length
        ? roles.map(announcementRoleLabel).join(', ')
        : 'All roles';
    return announcement?.excludeBanned ? `${roleSummary} · excluding banned` : roleSummary;
}

function formatAnnouncementSentAt(value) {
    if (value === null || value === undefined || value === '') return 'Never';
    const numeric = typeof value === 'number' || /^\d+$/.test(String(value).trim());
    if (numeric) {
        const raw = Number(value);
        if (!Number.isFinite(raw) || raw <= 0) return 'Never';
        const seconds = raw > 1e12 ? raw / 1000 : raw;
        return fmtDate(seconds);
    }
    const formatted = fmtTimestamp(value);
    return formatted && formatted !== '—' ? formatted : 'Never';
}

function renderAnnouncements() {
    const tbody = document.querySelector('#announcements-table tbody');
    if (!tbody) return;
    if (!informationAnnouncements.length) {
        tbody.innerHTML = '<tr><td colspan="7" class="muted">No information announcements yet.</td></tr>';
        return;
    }

    const manage = can('announcements.manage');
    tbody.innerHTML = informationAnnouncements.map(announcement => {
        const id = esc(announcement.id);
        const isEnabled = !!announcement.isEnabled;
        const statusBadge = isEnabled
            ? '<span class="status status-active">Enabled</span>'
            : '<span class="status status-inactive">Disabled</span>';
        const sentAt = formatAnnouncementSentAt(announcement.lastSentAt);
        const sentCount = Number(announcement.lastSentCount) || 0;
        const lastSent = sentAt === 'Never'
            ? '<span class="muted">Never</span>'
            : `<div>${esc(sentAt)}</div>${sentCount ? `<div class="muted">${esc(sentCount)} sent</div>` : ''}`;
        const actions = manage
            ? `<button type="button" class="btn btn-sm" data-action="edit-information-announcement" data-id="${id}">Edit</button>
               <button type="button" class="btn btn-sm" data-action="send-information-announcement" data-id="${id}" ${isEnabled ? '' : 'disabled title="Enable this announcement before sending"'}>Send now</button>
               <button type="button" class="btn btn-sm btn-danger" data-action="delete-information-announcement" data-id="${id}">Delete</button>`
            : '<span class="muted">—</span>';
        return `<tr>
            <td>${id}</td>
            <td><strong>${esc(announcement.title || 'Untitled')}</strong></td>
            <td>${announcementKindBadge(announcement.kind)}</td>
            <td>${statusBadge}</td>
            <td>${esc(announcementTargetSummary(announcement))}</td>
            <td>${lastSent}</td>
            <td><div class="btn-group">${actions}</div></td>
        </tr>`;
    }).join('');
}

async function loadAnnouncements() {
    if (!can('announcements.view')) {
        toast('error', 'The announcements.view permission is required.');
        return;
    }

    const tbody = document.querySelector('#announcements-table tbody');
    if (tbody) tbody.innerHTML = '<tr><td colspan="7" class="muted">Loading…</td></tr>';

    try {
        const [announcements, chats] = await Promise.all([
            api('/admin/announcements'),
            api('/admin/announcements/chats')
        ]);
        informationAnnouncements = Array.isArray(announcements) ? announcements : [];
        announcementKnownChats = Array.isArray(chats) ? chats : [];
        if (document.getElementById('announcement-chat-list')) renderAnnouncementChats();
        renderAnnouncements();
    } catch (e) {
        if (tbody) tbody.innerHTML = `<tr><td colspan="7" class="muted">${esc(e.message)}</td></tr>`;
        toast('error', e.message);
    }
}

function setAnnouncementEditorNotice(type, message) {
    const host = document.getElementById('announcement-editor-notice');
    if (!host) {
        if (message) toast(type || 'error', message);
        return;
    }
    host.className = `modal-notice modal-notice-${type || 'error'}`;
    host.textContent = message || '';
    host.hidden = !message;
}

function updateAnnouncementKindSections() {
    const kindEl = document.getElementById('announcement-kind');
    if (!kindEl) return;
    const kind = normalizeAnnouncementKind(kindEl.value);
    const groupSection = document.getElementById('announcement-group-section');
    const directSection = document.getElementById('announcement-direct-section');
    if (groupSection) groupSection.hidden = kind !== 'group';
    if (directSection) directSection.hidden = kind !== 'direct';
}

function renderAnnouncementChats() {
    const host = document.getElementById('announcement-chat-list');
    if (!host) return;
    const selected = announcementEditor?.selectedChatIds || new Set();
    if (!announcementKnownChats.length) {
        host.innerHTML = '<p class="muted">No known chats yet. Add the bot to a group/channel or enter a chat ID below.</p>';
        return;
    }
    host.innerHTML = announcementKnownChats.map(chat => {
        const botStatus = String(chat.botStatus || '').toLowerCase();
        const available = !!chat.isAnnouncementEnabled &&
            (botStatus === 'member' || botStatus === 'administrator');
        const checked = selected.has(Number(chat.chatId)) ? 'checked' : '';
        return `<div class="announcement-chat-row${available ? '' : ' is-disabled'}">
            <label class="announcement-chat-label">
                <input type="checkbox" class="announcement-chat" value="${esc(chat.chatId)}" ${checked} ${available ? '' : 'disabled'}>
                <span>
                    <strong>${esc(chat.title || `Chat ${chat.chatId}`)}</strong>
                    <small>${esc(chatTypeLabel(chat.chatType))} · ID ${esc(chat.chatId)}${chat.defaultThreadId ? ` · topic ${esc(chat.defaultThreadId)}` : ''} · ${esc(chatBotStatusLabel(chat.botStatus))}${chat.isAnnouncementEnabled ? '' : ' · announcements disabled'}</small>
                </span>
            </label>
            ${can('announcements.manage') ? `<button type="button" class="btn btn-sm btn-danger" data-action="remove-information-announcement-chat" data-chat="${esc(chat.chatId)}" title="Remove chat from the list">×</button>` : ''}
        </div>`;
    }).join('');
}

function openAnnouncementEditor(id = null) {
    if (!can('announcements.manage')) {
        toast('error', 'The announcements.manage permission is required.');
        return;
    }

    const existing = id === null || id === undefined
        ? null
        : informationAnnouncements.find(item => Number(item.id) === Number(id));
    if (id !== null && id !== undefined && !existing) {
        toast('error', 'Announcement not found.');
        return;
    }

    const selectedChatIds = new Set(
        (existing?.chatIds || [])
            .map(Number)
            .filter(chatId => Number.isFinite(chatId) && chatId !== 0)
    );
    announcementEditor = {
        id: existing ? Number(existing.id) : null,
        selectedChatIds
    };

    const kind = normalizeAnnouncementKind(existing?.kind);
    const selectedRoles = new Set(
        (existing?.targetRoles || []).map(normalizeAnnouncementRole).filter(Boolean)
    );
    const title = existing?.title || '';
    const text = existing?.text || '';
    const isEnabled = existing ? !!existing.isEnabled : true;
    const excludeBanned = existing ? !!existing.excludeBanned : true;

    showModal(`<div class="wide-dialog announcement-editor-dialog">
        <h3>${existing ? `Edit announcement #${esc(existing.id)}` : 'New announcement'}</h3>
        <div id="announcement-editor-notice" class="modal-notice" role="alert" hidden></div>
        <div class="form-group">
            <label for="announcement-title">Title</label>
            <input id="announcement-title" type="text" value="${esc(title)}" placeholder="Maintenance notice">
        </div>
        <div class="form-group">
            <label for="announcement-kind">Kind</label>
            <select id="announcement-kind">
                <option value="group" ${kind === 'group' ? 'selected' : ''}>Group broadcast</option>
                <option value="direct" ${kind === 'direct' ? 'selected' : ''}>Direct messages via bot</option>
            </select>
        </div>
        <div class="form-group">
            <label for="announcement-text">Text (up to 3500 characters)</label>
            <textarea id="announcement-text" rows="7" maxlength="3500" placeholder="Enter the announcement text...">${esc(text)}</textarea>
            <div class="hint"><span id="announcement-text-count">${text.length}</span> / 3500 characters</div>
        </div>
        <div class="form-group check-row">
            <input type="checkbox" id="announcement-enabled" ${isEnabled ? 'checked' : ''}>
            <label for="announcement-enabled" class="inline">Enabled</label>
        </div>
        <div id="announcement-group-section" class="announcement-modal-section" ${kind === 'group' ? '' : 'hidden'}>
            <h4>Group broadcast targets</h4>
            <p class="hint">Select the known chats that should receive this announcement. Unavailable chats are disabled.</p>
            <div id="announcement-chat-list" class="announcement-chat-list"></div>
            <div class="announcement-chat-add">
                <div class="form-group"><label for="announcement-chat-id">Chat ID</label><input id="announcement-chat-id" type="text" placeholder="-1001234567890"></div>
                <div class="form-group"><label for="announcement-thread-id">Topic (thread ID, optional)</label><input id="announcement-thread-id" type="number" min="1" placeholder="42"></div>
                <button type="button" class="btn" data-action="add-information-announcement-chat">Add chat</button>
            </div>
        </div>
        <div id="announcement-direct-section" class="announcement-modal-section" ${kind === 'direct' ? '' : 'hidden'}>
            <h4>Direct message targets</h4>
            <p class="hint">Select target roles. If none are selected, the announcement is sent to all roles.</p>
            <div class="settings-checks announcement-role-list">
                ${ANNOUNCEMENT_ROLE_OPTIONS.map(option => `<label class="check-inline">
                    <input type="checkbox" class="announcement-role" value="${option.value}" ${selectedRoles.has(option.value) ? 'checked' : ''}>
                    ${esc(option.label)}
                </label>`).join('')}
            </div>
            <div class="settings-checks">
                <label class="check-inline"><input type="checkbox" id="announcement-exclude-banned" ${excludeBanned ? 'checked' : ''}> Exclude banned users</label>
            </div>
        </div>
        <div class="btn-group">
            <button type="button" class="btn" data-action="close-modal">Cancel</button>
            <button type="button" class="btn btn-primary" data-action="save-information-announcement">${existing ? 'Save announcement' : 'Create announcement'}</button>
        </div>
    </div>`);

    renderAnnouncementChats();
    updateAnnouncementKindSections();
}

async function addAnnouncementChat() {
    if (!can('announcements.manage')) return;
    const chatIdRaw = val('announcement-chat-id');
    const chatId = Number(chatIdRaw);
    if (!chatIdRaw || !Number.isFinite(chatId) || chatId === 0) {
        toast('error', 'Enter a valid chat ID, for example -1001234567890.');
        return;
    }
    const threadIdRaw = val('announcement-thread-id');
    const threadId = threadIdRaw ? Number(threadIdRaw) : null;
    if (threadIdRaw && (!Number.isInteger(threadId) || threadId <= 0)) {
        toast('error', 'Topic ID must be a positive whole number.');
        return;
    }
    try {
        const existingChat = announcementKnownChats.find(item => Number(item.chatId) === chatId);
        const chatType = existingChat?.chatType || 'supergroup';
        const chat = await api('/admin/announcements/chats', {
            method: 'POST',
            body: JSON.stringify({
                chatId,
                defaultThreadId: threadId || null,
                chatType
            })
        });
        const savedChat = chat && typeof chat === 'object' && Number.isFinite(Number(chat.chatId))
            ? chat
            : {
                chatId,
                defaultThreadId: threadId || null,
                chatType,
                botStatus: 'member',
                isAnnouncementEnabled: true
            };
        const existingIndex = announcementKnownChats.findIndex(item => Number(item.chatId) === Number(savedChat.chatId));
        if (existingIndex >= 0) announcementKnownChats[existingIndex] = savedChat;
        else announcementKnownChats.push(savedChat);
        if (announcementEditor) {
            announcementEditor.selectedChatIds.add(Number(savedChat.chatId));
        }
        renderAnnouncementChats();
        const chatInput = document.getElementById('announcement-chat-id');
        const threadInput = document.getElementById('announcement-thread-id');
        if (chatInput) chatInput.value = '';
        if (threadInput) threadInput.value = '';
        toast('success', 'Chat added to the list.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function removeAnnouncementChat(chatId) {
    if (!can('announcements.manage')) return;
    if (!confirm(`Remove chat ${chatId} from known chats?`)) return;
    try {
        await api(`/admin/announcements/chats/${encodeURIComponent(chatId)}`, { method: 'DELETE' });
        announcementKnownChats = announcementKnownChats
            .filter(chat => Number(chat.chatId) !== Number(chatId));
        if (announcementEditor) {
            announcementEditor.selectedChatIds.delete(Number(chatId));
        }
        renderAnnouncementChats();
        toast('success', 'Chat removed.');
    } catch (e) {
        toast('error', e.message);
    }
}

async function saveAnnouncement() {
    if (!can('announcements.manage') || !announcementEditor) return;
    const id = announcementEditor.id;
    const title = val('announcement-title');
    const textEl = document.getElementById('announcement-text');
    const text = textEl ? String(textEl.value || '').trim() : '';
    const kind = normalizeAnnouncementKind(val('announcement-kind'));
    const isEnabled = !!document.getElementById('announcement-enabled')?.checked;
    if (!title) {
        toast('error', 'Enter an announcement title.');
        return;
    }
    if (!text) {
        toast('error', 'Enter the announcement text.');
        return;
    }
    const chatIds = kind === 'group'
        ? Array.from(announcementEditor.selectedChatIds || [])
            .map(Number)
            .filter(chatId => Number.isFinite(chatId) && chatId !== 0)
        : [];
    const targetRoles = kind === 'direct'
        ? Array.from(document.querySelectorAll('.announcement-role:checked'))
            .map(input => normalizeAnnouncementRole(input.value))
            .filter(Boolean)
        : [];
    const excludeBanned = kind === 'direct' &&
        !!document.getElementById('announcement-exclude-banned')?.checked;
    const payload = { title, text, kind, isEnabled, chatIds, targetRoles, excludeBanned };

    const saveBtn = document.querySelector('#modal-body [data-action="save-information-announcement"]');
    if (saveBtn) saveBtn.disabled = true;
    try {
        await api(`/admin/announcements${id ? `/${id}` : ''}`, {
            method: id ? 'PUT' : 'POST',
            body: JSON.stringify(payload)
        });
        closeModal();
        toast('success', id ? 'Announcement updated.' : 'Announcement created.');
        await loadAnnouncements();
    } catch (e) {
        if (saveBtn) saveBtn.disabled = false;
        setAnnouncementEditorNotice('error', e.message);
    }
}

async function deleteAnnouncement(id) {
    if (!can('announcements.manage')) return;
    const announcement = informationAnnouncements.find(item => Number(item.id) === Number(id));
    if (!confirm(`Delete announcement "${announcement?.title || `#${id}`}"?`)) return;
    try {
        await api(`/admin/announcements/${id}`, { method: 'DELETE' });
        toast('success', 'Announcement deleted.');
        await loadAnnouncements();
    } catch (e) {
        toast('error', e.message);
    }
}

async function sendAnnouncement(id) {
    if (!can('announcements.manage')) return;
    const announcement = informationAnnouncements.find(item => Number(item.id) === Number(id));
    if (!announcement) {
        toast('error', 'Announcement not found.');
        return;
    }
    if (!announcement.isEnabled) {
        toast('error', 'Enable the announcement before sending.');
        return;
    }
    if (!confirm(`Send announcement "${announcement.title || `#${id}`}" now?`)) return;
    try {
        const result = await api(`/admin/announcements/${id}/send`, { method: 'POST' });
        const message = result?.message || `Queued: ${Number(result?.queued) || 0}`;
        toast('success', message);
        await loadAnnouncements();
    } catch (e) {
        toast('error', e.message);
    }
}

// ---------- modal ----------

function showModal(html) {
    document.getElementById('modal-body').innerHTML = html;
    // Dialogs with tables or raw JSON (manifest, preset mods, Modrinth search) need room.
    const wide = /<(table|pre)\b|class="[^"]*\b(wide-dialog|log-view)\b/.test(html);
    const logs = /class="[^"]*\blog-view\b/.test(html);
    const modal = document.getElementById('modal');
    closeEditorRowMenu();
    modal.classList.toggle('wide', wide);
    modal.classList.toggle('logs', logs);
    modal.classList.remove('editor');
    modal.classList.add('active');
}

function closeModal() {
    const modal = document.getElementById('modal');
    if (modal.classList.contains('editor') && editorDirty &&
        !confirm('Discard unsaved changes?')) {
        return;
    }

    stopBuildLogRefresh();
    closeEditorRowMenu();
    modal.classList.remove('active', 'editor', 'logs');
    questionsModalNotice = null;
    editorDirty = false;
    editorBuild = null;
    editorFiles = [];
    editorDirectories = [];
    editorBreadcrumbs = [];
    editorCurrentPath = '';
    editorSelectedPath = null;
    editorFileContent = null;
    editorSearch = '';

    if (evidenceObjectUrl) {
        URL.revokeObjectURL(evidenceObjectUrl);
        evidenceObjectUrl = null;
    }
}

document.querySelector('.close').addEventListener('click', closeModal);
document.getElementById('modal').addEventListener('click', (e) => {
    if (e.target.id === 'modal') closeModal();
});

// ---------- user actions ----------

async function viewUser(id) {
    try {
        const s = await api(`/admin/users/${id}/statistics`);
        const roleClass = roleStatusClass(s.role);
        const ipRows = (s.ipHistory || []).map(h => `
            <tr>
                <td>${esc(h.ip)}</td>
                <td>${fmtDate(h.firstSeen)}</td>
                <td>${fmtDate(h.lastSeen)}</td>
                <td>${Number(h.seenCount) || 0}</td>
            </tr>`).join('');
        const ban = s.isBanned
            ? `<p class="hint">Banned: ${esc(s.banReason || 'no reason')} · ${fmtBanExpiry(s.banExpiresAt)} · by ${esc(s.bannedBy || '—')}</p>`
            : '';

        const renderEvidence = (files) => {
            if (!can('users.ban')) {
                return '<span class="muted">Evidence is available to staff with ban permission.</span>';
            }
            if (!files || !files.length) {
                return '<span class="muted">No evidence attached (legacy ban).</span>';
            }
            return files.map(file => `
                <button type="button"
                        class="evidence-chip ${file.isImage ? 'is-image' : ''}"
                        data-action="${file.isImage ? 'view-evidence' : 'download-evidence'}"
                        data-id="${file.id}"
                        data-name="${esc(file.fileName)}"
                        data-type="${esc(file.contentType)}"
                        title="${esc(file.fileName)} · ${fmtBytes(file.size)}">
                    <span class="evidence-kind">${file.isImage ? 'Image' : 'File'}</span>
                    <span class="evidence-name">${esc(file.fileName)}</span>
                    <small>${fmtBytes(file.size)}</small>
                </button>`).join('');
        };

        const banHistory = (s.bans || []).map(entry => `
            <div class="ban-history-item ${entry.isActive ? 'is-active' : ''}">
                <div class="ban-history-head">
                    <span class="status ${entry.isActive ? 'status-banned' : 'status-inactive'}">${entry.isActive ? 'Active' : 'Ended'}</span>
                    <span class="muted">${fmtDate(entry.createdAt)}</span>
                </div>
                <p class="ban-history-reason">${esc(entry.reason)}</p>
                <p class="muted">By ${esc(entry.bannedBy || '—')} · ${entry.expiresAt ? 'until ' + fmtDate(entry.expiresAt) : 'permanent'}</p>
                <div class="evidence-list">${renderEvidence(entry.evidence)}</div>
            </div>`).join('');

        showModal(`
            <h3>${esc(s.username)} <span class="status ${roleClass}">${esc(s.role)}</span></h3>
            <p class="muted">ID ${s.id} · UUID ${esc(s.uuid || '—')}</p>
            <div class="detail-grid">
                <div><span class="detail-label">Registered</span>${fmtDate(s.regDate)}</div>
                <div><span class="detail-label">Last login</span>${fmtDate(s.lastLogin)}</div>
                <div><span class="detail-label">Play time</span>${fmtPlayTime(s.playTime)}</div>
                <div><span class="detail-label">Murders / deaths</span>${Number(s.murders) || 0} / ${Number(s.deaths) || 0}</div>
                <div><span class="detail-label">Registration IP</span>${esc(s.regIp || '—')}</div>
                <div><span class="detail-label">Last IP</span>${esc(s.lastIp || '—')}</div>
                <div><span class="detail-label">Email</span>${esc(s.email || '—')}</div>
                <div><span class="detail-label">Status</span>${s.isBanned ? 'Banned' : 'OK'}</div>
            </div>
            ${ban}
            <h4>IP history</h4>
            ${ipRows
                ? `<div class="ip-history"><table class="table">
                       <thead><tr><th>IP</th><th>First seen</th><th>Last seen</th><th>Seen</th></tr></thead>
                       <tbody>${ipRows}</tbody>
                   </table></div>`
                : '<p class="muted">No login IPs recorded yet.</p>'}
            <h4>Ban history</h4>
            ${banHistory || '<p class="muted">No bans recorded.</p>'}
            <div class="btn-group">
                <button class="btn" data-action="close-modal">Close</button>
            </div>
        `);
    } catch (e) {
        toast('error', e.message);
    }
}

function toDateInputValue(date) {
    const parts = zonedParts(date);
    return `${parts.year}-${parts.month}-${parts.day}`;
}

function toTimeInputValue(date) {
    const parts = zonedParts(date);
    return `${parts.hour}:${parts.minute}`;
}

function banExpiryDate() {
    const date = val('ban-date');
    const time = val('ban-time');
    if (!date || !time) return null;
    try {
        return zonedWallTimeToDate(`${date}T${time}:00`);
    } catch {
        return null;
    }
}

function fmtRemaining(ms) {
    const totalMinutes = Math.max(0, Math.ceil(ms / 60000));
    const days = Math.floor(totalMinutes / 1440);
    const hours = Math.floor((totalMinutes % 1440) / 60);
    const minutes = totalMinutes % 60;
    if (days > 0) return `${days}d ${hours}h`;
    if (hours > 0) return `${hours}h ${minutes}m`;
    return `${minutes}m`;
}

function setBanExpiryFromNow(hours) {
    const date = new Date(Date.now() + Math.max(1, hours) * 3600 * 1000);
    const dateInput = document.getElementById('ban-date');
    const timeInput = document.getElementById('ban-time');
    if (dateInput) dateInput.value = toDateInputValue(date);
    if (timeInput) timeInput.value = toTimeInputValue(date);
    syncBanForm();
}

function syncBanForm() {
    const reason = val('ban-reason');
    const mode = val('ban-mode') || 'temporary';
    const permanent = mode === 'permanent';
    const expiry = banExpiryDate();
    const fileInput = document.getElementById('ban-evidence');
    const files = Array.from(fileInput?.files || []);
    const totalBytes = files.reduce((sum, file) => sum + file.size, 0);

    const validExpiry = permanent || (expiry !== null && expiry.getTime() > Date.now());
    const validFiles =
        files.length >= 1 &&
        files.length <= 5 &&
        totalBytes <= 40 * 1024 * 1024 &&
        files.every(file => file.size > 0 && file.size <= 10 * 1024 * 1024);
    const validReason = reason.length >= 10 && reason.length <= 2000;

    const button = document.querySelector('#modal-body [data-action="confirm-ban"]');
    if (button) button.disabled = !(validExpiry && validFiles && validReason);

    const fields = document.getElementById('ban-expiry-fields');
    if (fields) fields.style.display = permanent ? 'none' : '';

    const preview = document.getElementById('ban-expiry-preview');
    if (preview) {
        if (permanent) {
            preview.textContent = 'The account stays blocked until an administrator lifts the ban.';
        } else if (!expiry) {
            preview.textContent = 'Choose a ban end date and time.';
        } else if (expiry.getTime() <= Date.now()) {
            preview.textContent = 'The end date and time must be in the future.';
        } else {
            preview.textContent = `Until ${fmtDateTime(expiry)} · in ${fmtRemaining(expiry.getTime() - Date.now())}`;
        }
    }

    const hint = document.getElementById('ban-reason-hint');
    if (hint) {
        hint.textContent = `${reason.length} / 2000 · minimum 10 characters`;
        hint.classList.toggle('error', reason.length > 0 && reason.length < 10);
    }

    const list = document.getElementById('ban-evidence-list');
    if (list) {
        list.innerHTML = '';
        for (const file of files) {
            const tooLarge = file.size > 10 * 1024 * 1024;

            const item = document.createElement('li');
            if (tooLarge) item.className = 'invalid';

            const name = document.createElement('span');
            name.textContent = file.name;

            const details = document.createElement('small');
            details.textContent = `${fmtBytes(file.size)}${tooLarge ? ' · over 10 MB' : ''}`;

            item.append(name, details);
            list.append(item);
        }
    }
}

function banUser(el) {
    const id = el && el.dataset ? el.dataset.id : '';
    const username = el && el.dataset ? (el.dataset.username || '') : '';
    if (!id) return;

    showModal(`
        <h3>Ban ${esc(username || 'user #' + id)}</h3>
        <p class="hint">A written reason and at least one evidence file are required.</p>

        <div class="form-group">
            <label>Ban type</label>
            <select id="ban-mode">
                <option value="temporary">Temporary</option>
                <option value="permanent">Permanent</option>
            </select>
        </div>

        <div id="ban-expiry-fields">
            <div class="form-group">
                <label>Ban until (date and time)</label>
                <div class="ban-datetime-row">
                    <input type="date" id="ban-date">
                    <input type="time" id="ban-time" step="60">
                </div>
                <div class="ban-quick">
                    <button type="button" class="btn btn-sm" data-action="ban-quick" data-hours="1">+1 hour</button>
                    <button type="button" class="btn btn-sm" data-action="ban-quick" data-hours="24">+24 hours</button>
                    <button type="button" class="btn btn-sm" data-action="ban-quick" data-hours="168">+7 days</button>
                    <button type="button" class="btn btn-sm" data-action="ban-quick" data-hours="720">+30 days</button>
                </div>
                <p class="hint" id="ban-expiry-preview"></p>
            </div>
        </div>

        <div class="form-group">
            <label>Reason for the ban</label>
            <textarea id="ban-reason" rows="4" maxlength="2000" placeholder="Describe what happened and why this account is being blocked..."></textarea>
            <p class="hint" id="ban-reason-hint">0 / 2000 · minimum 10 characters</p>
        </div>

        <div class="form-group">
            <label>Evidence (required)</label>
            <input type="file" id="ban-evidence" multiple
                   accept=".png,.jpg,.jpeg,.webp,.gif,.bmp,.pdf,.txt,.log,.json,.csv,.zip,.doc,.docx,.mp4,.webm">
            <p class="hint">Screenshots, chat logs, documents or video. Up to 5 files, 10 MB each, 40 MB total.</p>
            <ul id="ban-evidence-list" class="evidence-picker"></ul>
        </div>

        <div class="btn-group">
            <button class="btn btn-danger" data-action="confirm-ban" data-id="${id}" disabled>Apply ban</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);

    const mode = document.getElementById('ban-mode');
    const reason = document.getElementById('ban-reason');
    const date = document.getElementById('ban-date');
    const time = document.getElementById('ban-time');
    const evidence = document.getElementById('ban-evidence');

    mode?.addEventListener('change', syncBanForm);
    reason?.addEventListener('input', syncBanForm);
    date?.addEventListener('input', syncBanForm);
    time?.addEventListener('input', syncBanForm);
    evidence?.addEventListener('change', syncBanForm);

    setBanExpiryFromNow(24);
}

async function confirmBan(id) {
    const button = document.querySelector('#modal-body [data-action="confirm-ban"]');
    const reason = val('ban-reason');
    const permanent = val('ban-mode') === 'permanent';
    const expiry = permanent ? null : banExpiryDate();
    const files = Array.from(document.getElementById('ban-evidence')?.files || []);

    if (reason.length < 10) {
        toast('error', 'Describe the reason in at least 10 characters.');
        return;
    }
    if (!permanent && (!expiry || expiry.getTime() <= Date.now())) {
        toast('error', 'Choose a ban end date and time in the future.');
        return;
    }
    if (!files.length) {
        toast('error', 'Attach at least one evidence file.');
        return;
    }

    const formData = new FormData();
    formData.append('reason', reason);
    if (expiry) formData.append('expiresAt', String(Math.floor(expiry.getTime() / 1000)));
    files.forEach(file => formData.append('evidence', file, file.name));

    if (button) {
        button.disabled = true;
        button.textContent = 'Applying ban…';
    }

    try {
        await api(`/admin/users/${id}/ban`, { method: 'POST', body: formData });
        closeModal();
        toast('success', 'User banned.');
        await loadUsers();
    } catch (e) {
        toast('error', e.message);
        if (button) {
            button.textContent = 'Apply ban';
            syncBanForm();
        }
    }
}

async function viewEvidence(el) {
    const id = el?.dataset?.id;
    const name = el?.dataset?.name || 'Evidence';
    const type = el?.dataset?.type || '';
    if (!id) return;

    if (!type.startsWith('image/')) {
        await downloadEvidence(el);
        return;
    }

    try {
        const blob = await apiBlob(`/admin/ban-evidence/${id}`);
        if (evidenceObjectUrl) URL.revokeObjectURL(evidenceObjectUrl);
        evidenceObjectUrl = URL.createObjectURL(blob);

        showModal(`
            <h3>${esc(name)}</h3>
            <div class="evidence-preview"><img src="${evidenceObjectUrl}" alt="${esc(name)}"></div>
            <div class="btn-group">
                <a class="btn" href="${evidenceObjectUrl}" download="${esc(name)}">Download</a>
                <button class="btn" data-action="close-modal">Close</button>
            </div>
        `);
    } catch (e) {
        toast('error', e.message);
    }
}

async function downloadEvidence(el) {
    const id = el?.dataset?.id;
    const name = el?.dataset?.name || 'evidence';
    if (!id) return;

    try {
        const blob = await apiBlob(`/admin/ban-evidence/${id}`);
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = name;
        document.body.appendChild(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (e) {
        toast('error', e.message);
    }
}

async function unbanUser(id) {
    if (!confirm('Lift the ban for user #' + id + '?')) return;
    try {
        await api(`/admin/users/${id}/unban`, { method: 'POST', body: JSON.stringify({}) });
        toast('success', 'Ban lifted.');
        await loadUsers();
    } catch (e) {
        toast('error', e.message);
    }
}

function changeRole(el) {
    const id = el && el.dataset ? el.dataset.id : '';
    const currentRole = el && el.dataset ? (el.dataset.role || 'user').toLowerCase() : 'user';
    if (!id) return;

    const availableRoles = ['user'];
    if (isAdmin || myRole === 'moderator') availableRoles.push('moderator');
    if (isAdmin) availableRoles.push('admin');

    const options = availableRoles.map(role =>
        `<option value="${esc(role)}" ${currentRole === role ? 'selected' : ''}>${esc(role[0].toUpperCase() + role.slice(1))}</option>`
    ).join('');

    showModal(`
        <h3>Change Role - User ${id}</h3>
        <div class="form-group">
            <label>New Role</label>
            <select id="new-role">
                ${options}
            </select>
        </div>
        <div class="btn-group">
            <button class="btn btn-primary" data-action="confirm-role" data-id="${id}">Change</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);
}

async function confirmRole(id) {
    try {
        const role = val('new-role');
        await api(`/admin/users/${id}/role`, {
            method: 'PATCH',
            body: JSON.stringify({ role })
        });
        closeModal();
        toast('success', 'Role updated.');
        await loadUsers();
    } catch (e) {
        toast('error', e.message);
    }
}

function changePassword(el) {
    const id = el && el.dataset ? el.dataset.id : '';
    const username = el && el.dataset ? (el.dataset.username || '') : '';
    if (!id) return;

    showModal(`
        <h3>Reset password - ${esc(username || id)}</h3>
        <div class="form-group">
            <label>New password (8–72 characters)</label>
            <input type="text" id="new-password" placeholder="New password">
        </div>
        <div class="btn-group">
            <button class="btn btn-primary" data-action="confirm-password" data-id="${id}">Save</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);
}

async function confirmPassword(id) {
    try {
        const password = val('new-password');
        if (!password || password.length < 8 || new TextEncoder().encode(password).length > 72) {
            toast('error', 'Password must be 8–72 bytes (UTF-8).');
            return;
        }
        await api(`/admin/users/${id}/change-password`, {
            method: 'PATCH',
            body: JSON.stringify({ newPassword: password })
        });
        closeModal();
        toast('success', 'Password changed.');
    } catch (e) {
        toast('error', e.message);
    }
}

function deleteUser(el) {
    const id = el && el.dataset ? el.dataset.id : '';
    const username = el && el.dataset ? (el.dataset.username || '') : '';
    if (!id || !username) return;

    showModal(`
        <h3>Delete account: ${esc(username)}</h3>
        <p class="hint" style="color: var(--danger, #e5484d)">
            This permanently deletes the account, its statistics, its ban history and all of its
            sessions. This action cannot be undone.
        </p>
        <div class="form-group">
            <label>Type <strong>${esc(username)}</strong> to confirm</label>
            <input type="text" id="delete-confirm-username" autocomplete="off" spellcheck="false" placeholder="${esc(username)}">
        </div>
        <div class="form-group">
            <label>Reason (required, at least 5 characters)</label>
            <textarea id="delete-reason" rows="3" maxlength="500" placeholder="Why is this account being deleted?"></textarea>
        </div>
        <div class="btn-group">
            <button class="btn btn-danger" data-action="confirm-delete-user" data-id="${id}" disabled>Delete permanently</button>
            <button class="btn" data-action="close-modal">Cancel</button>
        </div>
    `);

    const input = document.getElementById('delete-confirm-username');
    const reason = document.getElementById('delete-reason');
    const button = document.querySelector('#modal-body [data-action="confirm-delete-user"]');
    const sync = () => {
        if (!button) return;
        button.disabled =
            input.value.trim().toLowerCase() !== username.trim().toLowerCase() ||
            reason.value.trim().length < 5;
    };
    input.addEventListener('input', sync);
    reason.addEventListener('input', sync);
    input.focus();
}

async function confirmDeleteUser(id) {
    const input = document.getElementById('delete-confirm-username');
    const reason = document.getElementById('delete-reason');
    const button = document.querySelector('#modal-body [data-action="confirm-delete-user"]');
    const confirmUsername = input ? input.value.trim() : '';
    const deletionReason = reason ? reason.value.trim() : '';

    if (!confirmUsername) {
        toast('error', 'Type the username to confirm.');
        return;
    }
    if (deletionReason.length < 5) {
        toast('error', 'Provide a reason of at least 5 characters.');
        return;
    }

    if (button) button.disabled = true;

    try {
        await api(`/admin/users/${id}/delete`, {
            method: 'POST',
            body: JSON.stringify({ confirmUsername, reason: deletionReason })
        });
        closeModal();
        toast('success', 'User permanently deleted.');
        await loadUsers();
    } catch (e) {
        if (button) button.disabled = false;
        toast('error', e.message);
    }
}

// ---------- wiring ----------

document.getElementById('add-server-btn').addEventListener('click', addServer);
document.getElementById('add-build-btn').addEventListener('click', addBuild);
document.getElementById('import-modpack-btn').addEventListener('click', importModpack);

document.getElementById('downloads-save-settings-btn')?.addEventListener('click', saveDownloadSettings);
document.getElementById('downloads-sync-btn')?.addEventListener('click', syncDownloadsFromGitHub);
document.getElementById('downloads-add-btn')?.addEventListener('click', () => showDownloadArtifactModal(null));
document.getElementById('clean-builds-refresh-btn')?.addEventListener('click', loadCleanBuilds);
document.getElementById('downloads-clean-builds-refresh-btn')?.addEventListener('click', loadCleanBuilds);
document.getElementById('downloads-enabled-toggle')?.addEventListener('change', (e) => {
    downloadStateLabel(!!e.target.checked);
});
document.getElementById('download-upload-input')?.addEventListener('change', (e) => {
    const file = e.target.files && e.target.files[0];
    if (file) uploadDownloadFile(file);
    e.target.value = '';
});
document.getElementById('modal-body')?.addEventListener('change', (e) => {
    if (e.target && e.target.id === 'download-artifact-platform') {
        populateDownloadVariants(e.target.value, null);
    }
});

document.getElementById('user-search').addEventListener('input', (e) => {
    clearTimeout(searchTimer);
    const query = e.target.value.trim();
    searchTimer = setTimeout(() => {
        userQuery = query;
        loadUsers();
    }, 300);
});

document.getElementById('maintenance-toggle').addEventListener('change', async (e) => {
    try {
        await api(`/admin/status/maintenance?enabled=${e.target.checked}`, { method: 'POST' });
        document.getElementById('maintenance-state').textContent = e.target.checked ? 'ON' : 'OFF';
    } catch (err) {
        toast('error', err.message);
        e.target.checked = !e.target.checked;
        document.getElementById('maintenance-state').textContent = e.target.checked ? 'ON' : 'OFF';
    }
});

document.getElementById('timezone-save-btn')?.addEventListener('click', saveTimeZone);
document.getElementById('captcha-save-btn')?.addEventListener('click', saveCaptchaSettings);
document.getElementById('captcha-enabled-toggle')?.addEventListener('change', (e) => {
    captchaStateLabel(!!e.target.checked);
});

document.getElementById('login-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const btn = e.target.querySelector('button[type="submit"]');
    const errBox = document.getElementById('login-error');
    errBox.textContent = '';
    if (btn) { btn.disabled = true; btn.textContent = 'Signing in…'; }
    try {
        await login(
            document.getElementById('login-username').value,
            document.getElementById('login-password').value
        );
        const access = await loadAccess();
        if (!access.isAdmin && (!access.permissions || access.permissions.length === 0)) {
            logout();
            throw new Error('This account has no access to the admin panel.');
        }
        await loadPublicTimeZone();
        showScreen('main');
        selectPage('dashboard');
        loadPage('dashboard');
    } catch (err) {
        errBox.textContent = err.message;
    } finally {
        if (btn) { btn.disabled = false; btn.textContent = 'Sign in'; }
    }
});

document.getElementById('logout-btn').addEventListener('click', logout);

// Delegated handlers for table actions. Values travel through data-* attributes instead of
// being interpolated into inline JavaScript, which removes the XSS vector from user-controlled
// names/usernames/slugs.
document.addEventListener('click', (event) => {
    const target = event.target instanceof Element ? event.target : event.target.parentElement;
    const button = target ? target.closest('[data-action]') : null;
    if (!button) return;

    // Close any open row menu before running its action (but keep it when opening a new one).
    if (button.dataset.action !== 'editor-row-menu') {
        closeEditorRowMenu();
    }

    switch (button.dataset.action) {
        case 'editor-row-menu': showEditorRowMenu(button); break;
        case 'edit-server': editServer(Number(button.dataset.id)); break;
        case 'ping-server': pingServer(Number(button.dataset.id)); break;
        case 'server-stats': serverStats(Number(button.dataset.id)); break;
        case 'server-stats-window': serverStats(Number(button.dataset.id), Number(button.dataset.hours)); break;
        case 'refresh-server-stats': refreshServerStats(Number(button.dataset.id), Number(button.dataset.hours)); break;
        case 'repack-build': repackBuild(Number(button.dataset.id)); break;
        case 'delete-server': deleteServer(Number(button.dataset.id)); break;
        case 'edit-preset': editPreset(Number(button.dataset.id)); break;
        case 'manage-preset-mods': managePresetMods(Number(button.dataset.id)); break;
        case 'delete-preset': deletePreset(Number(button.dataset.id)); break;
        case 'save-preset': savePreset(Number(button.dataset.id)); break;
        case 'search-modrinth': searchModrinth(Number(button.dataset.id)); break;
        case 'upload-custom-mod': uploadCustomMod(Number(button.dataset.id)); break;
        case 'create-preset': createPreset(); break;
        case 'save-server': saveServer(button.dataset.id ? Number(button.dataset.id) : undefined); break;
        case 'add-server-auth-key': addServerAuthKey(Number(button.dataset.id)); break;
        case 'revoke-server-auth-key': revokeServerAuthKey(Number(button.dataset.server), button.dataset.fingerprint); break;
        case 'save-build': saveBuild(); break;
        case 'import-modpack-modrinth': importModpackFromModrinth(); break;
        case 'import-modpack-file': importModpackFromFile(); break;
        case 'mp-tab': switchModpackTab(button.dataset.tab); break;
        case 'delete-build': deleteBuild(Number(button.dataset.id)); break;
        case 'open-build-editor': openBuildEditor(Number(button.dataset.id)); break;
        case 'editor-tab': switchEditorTab(button.dataset.tab); break;
        case 'editor-open-file': selectEditorFile(button.dataset.path); break;
        case 'editor-dir': navigateEditorDirectory(button.dataset.path || ''); break;
        case 'editor-back': navigateEditorDirectory(editorCurrentPath); break;
        case 'editor-save-file': saveEditorFile(); break;
        case 'editor-download': downloadEditorFile(button.dataset.path || editorSelectedPath); break;
        case 'editor-delete': deleteEditorFile(button.dataset.path || editorSelectedPath); break;
        case 'editor-rename': renameEditorFile(button.dataset.path || editorSelectedPath); break;
        case 'editor-delete-dir': deleteEditorDirectory(button.dataset.path); break;
        case 'editor-upload': document.getElementById('editor-upload-input')?.click(); break;
        case 'editor-new-file': createEditorFile(); break;
        case 'editor-create-file': createEditorFileConfirm(); break;
        case 'editor-new-directory': createEditorDirectoryPrompt(); break;
        case 'editor-create-directory': createEditorDirectory(); break;
        case 'editor-save-settings': saveEditorSettings(); break;
        case 'editor-refresh-manifest': loadEditorManifest(); break;
        case 'editor-download-manifest': downloadEditorManifest(); break;
        case 'unban-user': unbanUser(Number(button.dataset.id)); break;
        case 'view-user': viewUser(Number(button.dataset.id)); break;
        case 'view-report': viewReport(Number(button.dataset.id)); break;
        case 'delete-report': deleteReport(Number(button.dataset.id)); break;
        case 'save-report': saveReport(Number(button.dataset.id)); break;
        case 'applications-tab': switchApplicationsTab(button.dataset.tab); break;
        case 'edit-application-campaign': openApplicationEditor(Number(button.dataset.id)); break;
        case 'save-application-campaign-editor': saveApplicationCampaignEditor(); break;
        case 'application-editor-tab': switchApplicationEditorTab(button.dataset.tab); break;
        case 'application-response-view': switchApplicationResponseView(button.dataset.view); break;
        case 'editor-apply-response-filter': applyEditorResponseFilter(); break;
        case 'editor-responses-page': {
            if (applicationEditor && !button.disabled) {
                applicationEditor.responsesPage = Number(button.dataset.page) || 1;
                loadEditorResponses();
            }
            break;
        }
        case 'editor-open-application': openEditorApplication(Number(button.dataset.id)); break;
        case 'editor-close-application': closeEditorApplication(); break;
        case 'export-editor-csv': exportEditorCampaignCsv(); break;
        case 'delete-application-campaign': deleteApplicationCampaign(Number(button.dataset.id)); break;
        case 'clone-application-campaign': cloneApplicationCampaign(Number(button.dataset.id)); break;
        case 'save-application-question': saveApplicationQuestion(
            currentQuestionsCampaign.id,
            button.dataset.id ? Number(button.dataset.id) : null); break;
        case 'edit-application-question': editApplicationQuestion(Number(button.dataset.id)); break;
        case 'cancel-edit-question':
            if (applicationEditor) {
                applicationEditor.editingQuestionId = null;
                renderApplicationEditor();
            }
            break;
        case 'delete-application-question': deleteApplicationQuestion(
            currentQuestionsCampaign.id,
            Number(button.dataset.id)); break;
        case 'restore-application-question': restoreApplicationQuestion(
            currentQuestionsCampaign.id,
            Number(button.dataset.id)); break;
        case 'question-move-up': moveApplicationQuestion(currentQuestionsCampaign.id, Number(button.dataset.index), -1); break;
        case 'question-move-down': moveApplicationQuestion(currentQuestionsCampaign.id, Number(button.dataset.index), 1); break;
        case 'question-template': applyQuestionTemplate(button.dataset.template); break;
        case 'add-question-option': addQuestionOption(); break;
        case 'question-option-up': moveQuestionOption(Number(button.dataset.index), -1); break;
        case 'question-option-down': moveQuestionOption(Number(button.dataset.index), 1); break;
        case 'question-option-remove': removeQuestionOption(Number(button.dataset.index)); break;
        case 'add-announcement-chat': addCampaignAnnouncementChat(); break;
        case 'remove-announcement-chat': removeCampaignAnnouncementChat(button.dataset.chat); break;
        case 'send-campaign-announcement': sendCampaignAnnouncement(button.dataset.id ? Number(button.dataset.id) : null); break;
        case 'edit-information-announcement': openAnnouncementEditor(Number(button.dataset.id)); break;
        case 'delete-information-announcement': deleteAnnouncement(Number(button.dataset.id)); break;
        case 'send-information-announcement': sendAnnouncement(Number(button.dataset.id)); break;
        case 'save-information-announcement': saveAnnouncement(); break;
        case 'add-information-announcement-chat': addAnnouncementChat(); break;
        case 'remove-information-announcement-chat': removeAnnouncementChat(button.dataset.chat); break;
        case 'view-application': viewApplication(Number(button.dataset.id)); break;
        case 'save-application-note': saveApplicationNote(Number(button.dataset.id)); break;
        case 'review-application': reviewApplication(Number(button.dataset.id)); break;
        case 'decide-application': decideApplication(Number(button.dataset.id), button.dataset.decision); break;
        case 'edit-access-grant': showAccessGrantModal(Number(button.dataset.id)); break;
        case 'save-access-grant': saveAccessGrant(button.dataset.id ? Number(button.dataset.id) : null); break;
        case 'revoke-access-grant': revokeAccessGrant(Number(button.dataset.id)); break;
        case 'download-report-file': downloadReportFile(button); break;
        case 'view-report-file': viewReportFile(button); break;
        case 'ban-user': banUser(button); break;
        case 'ban-quick': setBanExpiryFromNow(Number(button.dataset.hours) || 24); break;
        case 'confirm-ban': confirmBan(Number(button.dataset.id)); break;
        case 'view-evidence': viewEvidence(button); break;
        case 'download-evidence': downloadEvidence(button); break;
        case 'confirm-role': confirmRole(Number(button.dataset.id)); break;
        case 'confirm-password': confirmPassword(Number(button.dataset.id)); break;
        case 'delete-user': deleteUser(button); break;
        case 'confirm-delete-user': confirmDeleteUser(Number(button.dataset.id)); break;
        case 'save-role-permissions': saveRolePermissions(button.dataset.role); break;
        case 'save-telegram-command-access': saveTelegramCommandAccess(button.dataset.role); break;
        case 'edit-download-artifact': showDownloadArtifactModal(Number(button.dataset.id)); break;
        case 'save-download-artifact': saveDownloadArtifact(Number(button.dataset.id) || null); break;
        case 'upload-download-artifact': triggerDownloadUpload(Number(button.dataset.id)); break;
        case 'delete-download-artifact': deleteDownloadArtifact(Number(button.dataset.id)); break;
        case 'generate-clean-archive': generateCleanArchive(Number(button.dataset.id), button.dataset.force === 'true'); break;
        case 'copy-clean-archive-link': copyCleanArchiveLink(button); break;
        case 'toggle-clean-archive-distribution': toggleCleanArchiveDistribution(Number(button.dataset.id), button.dataset.enabled === 'true', button); break;
        case 'edit-clean-archive-description': showCleanArchiveDescriptionModal(Number(button.dataset.id)); break;
        case 'save-clean-archive-description': saveCleanArchiveDescription(Number(button.dataset.id)); break;
        case 'reset-clean-archive-description': resetCleanArchiveDescription(Number(button.dataset.id)); break;
        case 'rte-cmd': applyCleanDescriptionCommand(button.dataset.cmd, button.dataset.value); break;
        case 'close-modal': closeModal(); break;
        case 'view-build': viewBuild(button); break;
        case 'view-logs': viewBuildLogs(button); break;
        case 'change-role': changeRole(button); break;
        case 'change-password': changePassword(button); break;
        case 'toggle-mod': togglePresetMod(button); break;
        case 'delete-mod': deletePresetMod(button); break;
        case 'add-modrinth-mod': addModrinthMod(button); break;
    }
});

document.getElementById('builds-prev')?.addEventListener('click', () => {
    if (buildsPage > 1) {
        buildsPage--;
        loadBuilds();
    }
});

document.getElementById('builds-next')?.addEventListener('click', () => {
    if (buildsTotalPages > 0 && buildsPage < buildsTotalPages) {
        buildsPage++;
        loadBuilds();
    }
});

document.getElementById('builds-status-filter')?.addEventListener('change', (e) => {
    buildsStatus = e.target.value || '';
    buildsPage = 1;
    loadBuilds();
});

// Activity: filters and paging.
document.getElementById('activity-refresh-btn')?.addEventListener('click', () => loadActivity());

document.getElementById('activity-search')?.addEventListener('input', (e) => {
    clearTimeout(activitySearchTimer);
    const value = e.target.value.trim();
    activitySearchTimer = setTimeout(() => {
        activityQuery = value;
        loadActivity(true);
    }, 350);
});

document.getElementById('activity-range')?.addEventListener('change', (e) => {
    activityDays = Number(e.target.value) || 0;
    loadActivity(true);
});

document.getElementById('activity-action-filter')?.addEventListener('change', (e) => {
    activityAction = e.target.value || '';
    loadActivity(true);
});

document.getElementById('activity-actor-filter')?.addEventListener('change', (e) => {
    activityActor = e.target.value || '';
    loadActivity(true);
});

document.getElementById('activity-clear')?.addEventListener('click', clearActivityFilters);

document.getElementById('activity-prev')?.addEventListener('click', () => {
    if (activityPage > 1) {
        activityPage--;
        loadActivity();
    }
});

document.getElementById('activity-next')?.addEventListener('click', () => {
    if (activityTotalPages > 0 && activityPage < activityTotalPages) {
        activityPage++;
        loadActivity();
    }
});

// Game chat: filters, paging and live refresh.
document.getElementById('chat-refresh-btn')?.addEventListener('click', () => loadChat());

document.getElementById('chat-search')?.addEventListener('input', (e) => {
    clearTimeout(chatSearchTimer);
    const value = e.target.value.trim();
    chatSearchTimer = setTimeout(() => {
        chatQuery = value;
        loadChat(true);
    }, 350);
});

document.getElementById('chat-server-filter')?.addEventListener('change', (e) => {
    chatServerId = e.target.value || '';
    loadChat(true);
});

document.getElementById('chat-prev')?.addEventListener('click', () => {
    if (chatPage > 1) {
        chatPage--;
        loadChat();
    }
});

document.getElementById('chat-next')?.addEventListener('click', () => {
    if (chatTotalPages > 0 && chatPage < chatTotalPages) {
        chatPage++;
        loadChat();
    }
});

document.getElementById('chat-live-toggle')?.addEventListener('change', (e) => {
    chatLive = !!e.target.checked;
    if (chatLive) {
        startChatRefresh();
    } else {
        stopChatRefresh();
    }
});

// Player stats: filters and paging.
document.getElementById('player-stats-refresh-btn')?.addEventListener('click', () => loadPlayerStats());

document.getElementById('player-stats-search')?.addEventListener('input', (e) => {
    clearTimeout(playerStatsSearchTimer);
    const value = e.target.value.trim();
    playerStatsSearchTimer = setTimeout(() => {
        playerStatsQuery = value;
        loadPlayerStats(true);
    }, 350);
});

document.getElementById('player-stats-server-filter')?.addEventListener('change', (e) => {
    playerStatsServerId = e.target.value || '';
    loadPlayerStats(true);
});

document.getElementById('player-stats-prev')?.addEventListener('click', () => {
    if (playerStatsPage > 1) {
        playerStatsPage--;
        loadPlayerStats();
    }
});

document.getElementById('player-stats-next')?.addEventListener('click', () => {
    if (playerStatsTotalPages > 0 && playerStatsPage < playerStatsTotalPages) {
        playerStatsPage++;
        loadPlayerStats();
    }
});

// Crash reports: filters and paging.
document.getElementById('repack-all-builds-btn')?.addEventListener('click', repackAllBuilds);

document.getElementById('reports-refresh-btn')?.addEventListener('click', () => loadReports());

document.getElementById('reports-search')?.addEventListener('input', (e) => {
    clearTimeout(reportsSearchTimer);
    const value = e.target.value.trim();
    reportsSearchTimer = setTimeout(() => {
        reportsQuery = value;
        loadReports(true);
    }, 350);
});

document.getElementById('reports-status-filter')?.addEventListener('change', (e) => {
    reportsStatus = e.target.value || '';
    loadReports(true);
});

document.getElementById('reports-kind-filter')?.addEventListener('change', (e) => {
    reportsKind = e.target.value || '';
    loadReports(true);
});

document.getElementById('reports-prev')?.addEventListener('click', () => {
    if (reportsPage > 1) {
        reportsPage--;
        loadReports();
    }
});

document.getElementById('reports-next')?.addEventListener('click', () => {
    if (reportsTotalPages > 0 && reportsPage < reportsTotalPages) {
        reportsPage++;
        loadReports();
    }
});

// Applications / Access Gate controls.
document.getElementById('applications-refresh-btn')?.addEventListener('click', () => loadApplications());
document.getElementById('add-application-campaign-btn')?.addEventListener('click', () => openApplicationEditor(null, 'recruitment'));
document.getElementById('add-application-survey-btn')?.addEventListener('click', () => openApplicationEditor(null, 'survey'));
document.getElementById('add-access-grant-btn')?.addEventListener('click', () => showAccessGrantModal(null));
document.getElementById('access-gate-save-btn')?.addEventListener('click', saveAccessGateSettings);
document.getElementById('applications-export-btn')?.addEventListener('click', exportApplications);

document.getElementById('applications-search')?.addEventListener('input', (e) => {
    clearTimeout(applicationsSearchTimer);
    const value = e.target.value.trim();
    applicationsSearchTimer = setTimeout(() => {
        applicationsQuery = value;
        loadApplicationSubmissions(true);
    }, 350);
});

document.getElementById('applications-campaign-filter')?.addEventListener('change', (e) => {
    applicationsCampaignId = e.target.value || '';
    loadApplicationSubmissions(true);
});

document.getElementById('applications-status-filter')?.addEventListener('change', (e) => {
    applicationsStatus = e.target.value || '';
    loadApplicationSubmissions(true);
});

document.getElementById('applications-prev')?.addEventListener('click', () => {
    if (applicationsPage > 1) {
        applicationsPage--;
        loadApplicationSubmissions();
    }
});

document.getElementById('applications-next')?.addEventListener('click', () => {
    if (applicationsTotalPages > 0 && applicationsPage < applicationsTotalPages) {
        applicationsPage++;
        loadApplicationSubmissions();
    }
});

document.getElementById('access-grants-search')?.addEventListener('input', (e) => {
    clearTimeout(accessGrantsSearchTimer);
    const value = e.target.value.trim();
    accessGrantsSearchTimer = setTimeout(() => {
        accessGrantsQuery = value;
        loadAccessGrants(true);
    }, 350);
});

document.getElementById('access-grants-status-filter')?.addEventListener('change', (e) => {
    accessGrantsStatus = e.target.value || '';
    loadAccessGrants(true);
});

document.getElementById('access-grants-source-filter')?.addEventListener('change', (e) => {
    accessGrantsSource = e.target.value || '';
    loadAccessGrants(true);
});

document.getElementById('access-grants-prev')?.addEventListener('click', () => {
    if (accessGrantsPage > 1) {
        accessGrantsPage--;
        loadAccessGrants();
    }
});

document.getElementById('access-grants-next')?.addEventListener('click', () => {
    if (accessGrantsTotalPages > 0 && accessGrantsPage < accessGrantsTotalPages) {
        accessGrantsPage++;
        loadAccessGrants();
    }
});

// Information announcements controls.
document.getElementById('announcements-refresh-btn')?.addEventListener('click', () => loadAnnouncements());
document.getElementById('add-announcement-btn')?.addEventListener('click', () => openAnnouncementEditor(null));

document.addEventListener('change', (e) => {
    if (e.target?.id === 'announcement-kind') {
        updateAnnouncementKindSections();
        return;
    }
    if (e.target?.classList?.contains('announcement-chat') && announcementEditor) {
        const chatId = Number(e.target.value);
        if (Number.isFinite(chatId) && chatId !== 0) {
            if (e.target.checked) announcementEditor.selectedChatIds.add(chatId);
            else announcementEditor.selectedChatIds.delete(chatId);
        }
    }
});

document.addEventListener('input', (e) => {
    if (e.target?.id === 'announcement-text') {
        const counter = document.getElementById('announcement-text-count');
        if (counter) counter.textContent = String(String(e.target.value || '').length);
    }
});

// Build editor: live search and dirty tracking. The file list is re-rendered on every
// keystroke, but only the first 500 matches are inserted to keep huge builds responsive.
document.addEventListener('input', (e) => {
    if (e.target.id === 'editor-file-search') {
        editorSearch = e.target.value || '';
        renderDirectoryRows();
    }

    if (e.target.id === 'editor-textarea') {
        editorDirty = true;
        const dirty = document.getElementById('editor-dirty');
        if (dirty) dirty.textContent = 'Unsaved changes';
    }

    if (e.target.classList?.contains('question-option-label')) {
        const index = Number(e.target.dataset.optionIndex);
        if (Number.isInteger(index) && questionOptionDraft[index]) {
            questionOptionDraft[index].label = e.target.value;
        }
        renderQuestionPreview();
    }
    if (['question-title', 'question-help', 'question-min-length', 'question-max-length',
        'question-min', 'question-max', 'question-min-selected', 'question-max-selected',
        'question-required', 'question-integer', 'question-rating-min-label',
        'question-rating-max-label'].includes(e.target.id)) {
        renderQuestionPreview();
    }
    if (e.target.id === 'campaign-announcement-text') {
        renderCampaignAnnouncementPreview();
    }
    if (e.target.id === 'campaign-title' && campaignModalIsNew && !campaignSlugTouched) {
        const slugInput = document.getElementById('campaign-slug');
        if (slugInput) slugInput.value = transliterateSlug(e.target.value);
    }
    if (e.target.id === 'campaign-slug') {
        campaignSlugTouched = true;
    }
});

document.addEventListener('change', (e) => {
    if (e.target.id === 'editor-upload-input') {
        uploadEditorFiles(e.target.files);
        return;
    }
    if (e.target instanceof HTMLSelectElement && e.target.classList.contains('file-policy-select')) {
        updateEditorFilePolicy(e.target.dataset.policyPath || '', e.target.value, e.target);
    }

    if (e.target.id === 'question-type') {
        updateQuestionConfigFields();
    }
    if (['question-required', 'question-integer', 'question-rating-max'].includes(e.target.id)) {
        renderQuestionPreview();
    }
    if (e.target.classList?.contains('campaign-announcement-chat') && applicationEditor) {
        applicationEditor.selectedChatIds = new Set(selectedCampaignAnnouncementChatIds());
        renderCampaignAnnouncementPreview();
    }
});

// Drag files from the desktop straight into the build editor's directory view.
// Only the directory view is a drop target; the inline file editor keeps its normal
// browser behaviour.
document.addEventListener('dragenter', (event) => {
    if (!editorFileDropZone(event)) return;
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
    setEditorDropOverlay(true);
});

document.addEventListener('dragover', (event) => {
    if (!editorFileDropZone(event)) return;
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
});

document.addEventListener('dragleave', (event) => {
    const zone = editorDropTarget(event);
    if (!zone) return;

    const next = event.relatedTarget;
    if (next instanceof Node && zone.contains(next)) return;

    setEditorDropOverlay(false);
});

document.addEventListener('drop', (event) => {
    const zone = editorDropTarget(event);
    if (!zone || !editorBuild || editorSelectedPath) return;

    event.preventDefault();
    setEditorDropOverlay(false);

    const files = Array.from(event.dataTransfer?.files || []);
    if (!files.length) {
        toast('error', 'No files were dropped. Drag files, not folders.');
        return;
    }

    uploadEditorFiles(files);
});

// The row action menu is fixed-positioned to avoid being clipped by the file table.
document.addEventListener('click', (event) => {
    const target = event.target instanceof Element ? event.target : null;
    if (!target) return;

    if (target.closest('#editor-row-menu') ||
        target.closest('[data-action="editor-row-menu"]')) {
        return;
    }

    closeEditorRowMenu();
}, true);

// ---------- init ----------

function showScreen(name) {
    document.querySelectorAll('.screen').forEach(s => s.classList.remove('active'));
    document.getElementById(`${name}-screen`).classList.add('active');
}

if (token) {
    boot();
} else {
    showScreen('login');
}

async function boot() {
    try {
        const access = await loadAccess();
        if (!access.isAdmin && (!access.permissions || access.permissions.length === 0)) {
            logout();
            return;
        }
        await loadPublicTimeZone();
        showScreen('main');
        selectPage('dashboard');
        loadPage('dashboard');
    } catch (e) {
        console.error(e);
        logout();
    }
}
