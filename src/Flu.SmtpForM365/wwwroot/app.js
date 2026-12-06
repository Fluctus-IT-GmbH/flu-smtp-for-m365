'use strict';
// Fluctus SMTP for Microsoft 365 – Verwaltung. Alle Texte aus Mails werden nur per textContent ausgegeben (kein innerHTML).

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];

const state = { settings: null, logSeq: 0, activeTab: 'uebersicht', setupDefaultsApplied: false, setupEditing: false, setupCurrent: null };

// ---------- API ----------
async function api(path, options = {}) {
  const opts = { credentials: 'same-origin', headers: {}, ...options };
  if (opts.method && opts.method !== 'GET') opts.headers['X-Relay-Request'] = '1';
  if (opts.body && typeof opts.body !== 'string') {
    opts.headers['Content-Type'] = 'application/json';
    opts.body = JSON.stringify(opts.body);
  }
  const res = await fetch(path, opts);
  if (res.ok && options.onResponse) options.onResponse(res);
  if (res.status === 401) throw new Error('Nicht angemeldet. Bitte die Seite neu laden und mit einem Windows-Konto anmelden.');
  if (res.status === 403) throw new Error(await accessMessage());
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) {
    const err = new Error((data && (data.error || (data.errors && data.errors.join(' ')))) || `Fehler ${res.status}`);
    err.data = data;
    throw err;
  }
  return data;
}

// Verständliche Meldung, wenn die Windows-Anmeldung klappt, das Konto aber keinen Zugriff hat.
async function accessMessage() {
  if (state.accessMessage) return state.accessMessage;
  let msg = 'Kein Zugriff. Die Verwaltung ist lokalen Administratoren und der Gruppe „Fluctus SMTP for Microsoft 365 Admins“ vorbehalten.';
  try {
    const res = await fetch('/api/access', { credentials: 'same-origin' });
    if (res.ok) {
      const a = await res.json();
      msg = `Kein Zugriff für ${a.name}. Zugelassen sind lokale Administratoren und Mitglieder von: ${a.groups.join(', ')}.`;
      msg += a.unelevatedAdministrator
        ? ' Sie sind Administrator, aber der Browser läuft ohne erhöhte Rechte (Benutzerkontensteuerung). Entweder den Browser „Als Administrator ausführen“ oder Ihr Konto in eine der Gruppen aufnehmen.'
        : ' Wurde Ihr Konto gerade in eine Gruppe aufgenommen, bitte einmal ab- und wieder anmelden.';
    }
  } catch { /* Standardtext */ }
  state.accessMessage = msg;
  return msg;
}

function showGlobalError(msg) {
  const el = $('#global-error');
  el.textContent = msg || '';
  el.hidden = !msg;
}

// ---------- Formatierung ----------
const fmtNum = n => new Intl.NumberFormat('de-DE').format(n ?? 0);
const fmtDate = d => d ? new Date(d).toLocaleString('de-DE', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) + ' Uhr' : '–';
const fmtDay = d => d ? new Date(d).toLocaleDateString('de-DE', { day: '2-digit', month: '2-digit', year: 'numeric' }) : '–';
function fmtSize(b) {
  if (b >= 1024 * 1024) return (b / 1024 / 1024).toLocaleString('de-DE', { maximumFractionDigits: 1 }) + ' MB';
  if (b >= 1024) return Math.round(b / 1024).toLocaleString('de-DE') + ' KB';
  return b + ' B';
}
function fmtRelative(d) {
  const sec = Math.round((new Date(d) - Date.now()) / 1000);
  if (sec <= 5) return 'gleich';
  if (sec < 90) return `in ${sec} s`;
  if (sec < 5400) return `in ${Math.round(sec / 60)} min`;
  return `in ${Math.round(sec / 3600)} h`;
}

function el(tag, attrs = {}, ...children) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (k === 'class') e.className = v;
    else if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (v !== undefined && v !== null) e.setAttribute(k, v);
  }
  for (const c of children) if (c !== null && c !== undefined) e.append(c instanceof Node ? c : document.createTextNode(String(c)));
  return e;
}

function setStatus(id, ok, text, detail) {
  const line = $('#' + id);
  line.textContent = text;
  line.classList.toggle('ok', ok === true);
  line.classList.toggle('bad', ok === false);
  $('#' + id + '-detail').textContent = detail || '';
}

// ---------- Reiter ----------
function activateTab(name) {
  state.activeTab = name;
  $$('.tabs button').forEach(b => b.classList.toggle('active', b.dataset.tab === name));
  $$('.tab').forEach(t => t.classList.toggle('active', t.id === 'tab-' + name));
  history.replaceState(null, '', '#' + name);
  if (name === 'warteschlange') loadQueue();
  if (name === 'protokoll') loadLog(true);
  // Ohne ungespeicherte Eingaben immer den aktuellen Stand zeigen (der Assistent kann ihn geändert haben).
  if (name === 'einstellungen' && (!state.settings || !state.settingsDirty)) loadSettings();
  if (name === 'm365') loadSetup();
}

// ---------- Übersicht ----------
const ICON_OK = '<svg viewBox="0 0 24 24"><path d="m5 12 4.5 4.5L19 7"/></svg>';
const ICON_WARN = '<svg viewBox="0 0 24 24"><path d="M12 7v6M12 17h.01"/></svg>';

async function loadStatus() {
  try {
    const s = await api('/api/status');
    showGlobalError(null);
    $('#meta-user').textContent = s.user || 'Entwicklungsmodus';
    $('#meta-server').textContent = s.machine;
    $('#meta-version').textContent = 'Version ' + s.version;
    $('#log-path').textContent = 'Protokolldateien: ' + s.dataDirectory + '\\logs';

    $('#kpi-sent').textContent = fmtNum(s.stats.sent);
    $('#kpi-pending').textContent = fmtNum(s.queue.pending);
    $('#kpi-failed').textContent = fmtNum(s.queue.failed);
    $('#kpi-rejected').textContent = fmtNum(s.stats.rejected);
    $('#kpi-failed').closest('.kpi').classList.toggle('alarm', s.queue.failed > 0);

    const badge = $('#tab-queue-count');
    const total = s.queue.pending + s.queue.failed;
    badge.textContent = total;
    badge.hidden = total === 0;

    if (s.smtp.listening) setStatus('st-smtp', true, 'Lauscht auf ' + s.smtp.endpoint,
      `STARTTLS ${s.smtp.startTls ? 'an' : 'aus'} · Höchstgröße ${fmtSize(s.limits.effective)}`);
    else setStatus('st-smtp', false, 'Nicht aktiv', s.smtp.error || '');

    if (!s.graph.configured) setStatus('st-graph', false, 'Nicht eingerichtet', 'Unter „Microsoft 365“ den Assistenten starten.');
    else if (s.worker.lastError && s.worker.lastErrorAt && Date.now() - new Date(s.worker.lastErrorAt) < 15 * 60 * 1000 && s.queue.pending > 0)
      setStatus('st-graph', false, 'Zustellung gestört', s.worker.lastError);
    else setStatus('st-graph', true, 'Eingerichtet', `Anwendung ${s.graph.clientId}` + (s.stats.lastSentAt ? ` · zuletzt gesendet ${fmtDate(s.stats.lastSentAt)}` : ''));

    const c = s.certificate;
    if (!c.thumbprint) setStatus('st-cert', false, 'Kein Zertifikat', '');
    else if (c.problem) setStatus('st-cert', false, 'Problem', c.problem);
    else setStatus('st-cert', true, 'Gültig bis ' + fmtDay(c.notAfter), c.subject);

    const list = $('#checks');
    list.replaceChildren(...s.checks.map(ch => {
      const level = ch.level === 0 || ch.level === 'Ok' ? 'ok' : (ch.level === 2 || ch.level === 'Error' ? 'err' : 'warn');
      const ci = el('div', { class: 'ci' });
      ci.innerHTML = level === 'ok' ? ICON_OK : ICON_WARN; // statische Symbole, keine Daten
      return el('li', { class: level }, ci, el('div', {}, el('strong', {}, ch.title), el('span', {}, ch.detail)));
    }));
  } catch (e) {
    showGlobalError(e.message);
  }
}

async function testConnection(btn) {
  const box = $('#test-connection-result');
  btn.disabled = true;
  box.hidden = false;
  box.className = 'banner';
  box.textContent = 'Melde mich bei Microsoft 365 an …';
  try {
    const r = await api('/api/test/connection', { method: 'POST' });
    box.className = 'banner' + (r.ok && r.tenantWide.length === 0 ? '' : ' banner-error');
    box.textContent = r.message + (r.roles && r.roles.length ? ` Rollen im Token: ${r.roles.join(', ')}.` : '');
  } catch (e) {
    box.className = 'banner banner-error';
    box.textContent = e.message;
  } finally {
    btn.disabled = false;
  }
}

async function sendTestMail(form) {
  const box = $('#test-mail-result');
  const btn = $('button[type=submit]', form);
  btn.disabled = true;
  try {
    const r = await api('/api/test/mail', { method: 'POST', body: { from: form.from.value.trim(), to: form.to.value.trim() } });
    box.className = 'banner';
    box.textContent = `Testmail in die Warteschlange gelegt (Auftrag ${r.id}). Das Ergebnis steht gleich unter Warteschlange und Protokoll.`;
    loadStatus();
  } catch (e) {
    box.className = 'banner banner-error';
    box.textContent = e.message;
  } finally {
    box.hidden = false;
    btn.disabled = false;
  }
}

// ---------- Einstellungen ----------
const lines = v => (v || '').split(/\r?\n/).map(x => x.trim()).filter(Boolean);
const csv = v => (v || '').split(/[,;\s]+/).map(x => x.trim()).filter(Boolean);

function getPath(obj, path) { return path.split('.').reduce((o, k) => (o == null ? o : o[k]), obj); }
function setPath(obj, path, value) {
  const keys = path.split('.');
  let o = obj;
  for (const k of keys.slice(0, -1)) o = o[k] ??= {};
  o[keys.at(-1)] = value;
}

function fillSettings(s) {
  const form = $('#form-settings');
  for (const input of $$('[name]', form)) {
    const name = input.name;
    let v = getPath(s, name);
    if (name === 'delivery.senderMappings') v = (v || []).map(m => `${m.from} = ${m.mailbox}`).join('\n');
    else if (name === 'notifications.recipients') v = (v || []).join(', ');
    else if (Array.isArray(v)) v = v.join('\n');
    if (input.type === 'checkbox') input.checked = !!v;
    else input.value = v ?? '';
  }
  updateDependentFields();
}

function readSettings() {
  const s = structuredClone(state.settings);
  const form = $('#form-settings');
  for (const input of $$('[name]', form)) {
    const name = input.name;
    let v;
    if (input.type === 'checkbox') v = input.checked;
    else if (input.type === 'number') v = Number(input.value);
    else if (name === 'smtp.allowList' || name === 'delivery.allowedSenders') v = lines(input.value);
    else if (name === 'notifications.recipients') v = csv(input.value);
    else if (name === 'delivery.senderMappings') v = lines(input.value).map(l => {
      const [from, mailbox] = l.split('=').map(x => (x || '').trim());
      return { from, mailbox };
    });
    else v = input.value.trim();
    setPath(s, name, v);
  }
  return s;
}

function updateDependentFields() {
  const form = $('#form-settings');
  const large = form['delivery.largeMessagesEnabled'].checked;
  form['delivery.maxMessageSizeMb'].disabled = !large;
  $('#large-hint').hidden = !large;
  form['smtp.startTlsCertificateThumbprint'].disabled = !form['smtp.startTlsEnabled'].checked;
  const rewrite = form['delivery.rewriteUnknownSenders'];
  rewrite.disabled = !form['delivery.sendingMailbox'].value.trim();
  if (rewrite.disabled) rewrite.checked = false;
  const notify = form['notifications.enabled'].checked;
  form['notifications.fromMailbox'].disabled = !notify;
  form['notifications.recipients'].disabled = !notify;
}

async function loadSettings() {
  try {
    state.settings = await api('/api/settings', { onResponse: r => (state.settingsEtag = r.headers.get('ETag')) });
    fillSettings(state.settings);
    state.settingsDirty = false;
    $('#settings-errors').hidden = true;
  } catch (e) {
    showGlobalError(e.message);
  }
}

async function saveSettings(form) {
  const errBox = $('#settings-errors');
  const saved = $('#settings-saved');
  const btn = $('button[type=submit]', form);
  btn.disabled = true;
  saved.hidden = true;
  try {
    state.settings = await api('/api/settings', {
      method: 'PUT', body: readSettings(), headers: { 'If-Match': state.settingsEtag || '' },
      onResponse: r => (state.settingsEtag = r.headers.get('ETag')),
    });
    fillSettings(state.settings);
    state.settingsDirty = false;
    errBox.hidden = true;
    saved.hidden = false;
    setTimeout(() => (saved.hidden = true), 4000);
    loadStatus();
  } catch (e) {
    const errors = e.data && e.data.errors ? e.data.errors : [e.message];
    const reload = el('button', { type: 'button', class: 'btn btn-secondary' }, 'Neu laden');
    reload.addEventListener('click', () => loadSettings());
    errBox.replaceChildren(el('strong', {}, e.data && e.data.conflict ? 'Nicht gespeichert:' : 'Bitte prüfen:'),
      el('ul', {}, ...errors.map(x => el('li', {}, x))), ...(e.data && e.data.conflict ? [reload] : []));
    errBox.hidden = false;
    errBox.scrollIntoView({ behavior: 'smooth', block: 'center' });
  } finally {
    btn.disabled = false;
  }
}

// ---------- Warteschlange ----------
async function loadQueue() {
  try {
    const items = await api('/api/queue');
    const pending = items.filter(i => i.state === 'Pending');
    const failed = items.filter(i => i.state === 'Failed').sort((a, b) => new Date(b.failedAt) - new Date(a.failedAt));

    $('#table-pending tbody').replaceChildren(...pending.map(i => el('tr', {},
      el('td', {}, fmtDate(i.receivedAt)),
      el('td', { class: 'wrap-text' }, i.from),
      el('td', { class: 'wrap-text' }, i.recipients.join(', ')),
      el('td', { class: 'wrap-text' }, i.subject || '(ohne Betreff)'),
      el('td', {}, fmtSize(i.size)),
      el('td', {}, String(i.attempts)),
      el('td', { class: 'wrap-text' }, fmtRelative(i.nextAttemptAt), i.lastError ? el('div', { class: 'err' }, i.lastError) : null),
      el('td', { class: 'actions-cell' },
        el('button', { class: 'btn btn-small btn-danger-text', onclick: () => removeItem(i) }, 'Löschen')),
    )));
    $('#table-pending').hidden = pending.length === 0;
    $('#empty-pending').hidden = pending.length > 0;

    $('#table-failed tbody').replaceChildren(...failed.map(i => el('tr', {},
      el('td', {}, fmtDate(i.failedAt)),
      el('td', { class: 'wrap-text' }, i.from),
      el('td', { class: 'wrap-text' }, i.recipients.join(', ')),
      el('td', { class: 'wrap-text' }, i.subject || '(ohne Betreff)'),
      el('td', {}, fmtSize(i.size)),
      el('td', { class: 'wrap-text' }, el('span', { class: 'err' }, i.lastError || '')),
      el('td', { class: 'actions-cell' },
        el('button', { class: 'btn btn-small btn-secondary', onclick: () => retryItem(i) }, 'Erneut senden'),
        el('button', { class: 'btn btn-small btn-danger-text', onclick: () => removeItem(i) }, 'Löschen')),
    )));
    $('#table-failed').hidden = failed.length === 0;
    $('#empty-failed').hidden = failed.length > 0;
  } catch (e) {
    showGlobalError(e.message);
  }
}

async function retryItem(i) {
  try { await api(`/api/queue/${encodeURIComponent(i.id)}/retry`, { method: 'POST' }); }
  catch (e) { showGlobalError(e.message); }
  loadQueue(); loadStatus();
}

async function removeItem(i) {
  if (!confirm(`Mail „${i.subject || '(ohne Betreff)'}“ von ${i.from} endgültig löschen? Sie wird dann nicht zugestellt.`)) return;
  try { await api(`/api/queue/${encodeURIComponent(i.id)}`, { method: 'DELETE' }); }
  catch (e) { showGlobalError(e.message); }
  loadQueue(); loadStatus();
}

// ---------- Protokoll ----------
async function loadLog(reset) {
  if (reset) { state.logSeq = 0; $('#log').replaceChildren(); }
  try {
    const entries = await api('/api/log?after=' + state.logSeq);
    if (!entries.length) return;
    state.logSeq = entries.at(-1).seq;
    const onlyProblems = $('#log-only-problems').checked;
    const box = $('#log');
    const frag = document.createDocumentFragment();
    for (const e of entries) {
      if (onlyProblems && !['WARNUNG', 'FEHLER', 'KRITISCH'].includes(e.level)) continue;
      const t = new Date(e.time).toLocaleTimeString('de-DE');
      frag.append(el('div', { class: 'l-' + e.level },
        el('span', { class: 't' }, t + ' '), e.level.padEnd(8, ' '), el('span', { class: 'c' }, e.category + ': '), e.message));
    }
    box.append(frag);
    while (box.childElementCount > 1500) box.firstElementChild.remove();
    if ($('#log-follow').checked) box.scrollTop = box.scrollHeight;
  } catch (e) {
    showGlobalError(e.message);
  }
}

// ---------- Einrichtungsassistent ----------
async function loadSetup() {
  try {
    const s = await api('/api/setup');
    const form = $('#form-setup');
    const running = !!(s.job && s.job.state === 'Running');
    $('#setup-unavailable').hidden = s.available;
    $('#btn-setup').disabled = !s.available || running;
    $('#btn-setup-change').disabled = !s.available || running;
    $('#btn-setup-renew').disabled = !s.available || running;
    state.setupCurrent = s.current;

    // Nach einem abgeschlossenen Lauf das Formular wieder auf den eingerichteten Stand setzen.
    const finished = !!(s.job && s.job.state !== 'Running' && s.job.state !== 'WaitingForSignIn');
    if (!state.setupDefaultsApplied || (finished && state.lastJobState === 'Running')) {
      state.setupDefaultsApplied = true;
      applySetupDefaults(s.defaults);
      state.setupEditing = false;
    }
    renderSetupMode(s);

    const notice = $('#setup-notice');
    notice.textContent = s.notice || '';
    notice.hidden = !s.notice;

    const job = s.job;
    const list = $('#setup-steps');
    const msg = $('#setup-message');
    if (!job) {
      $('#setup-summary').textContent = s.configured
        ? 'Die Verbindung ist eingerichtet. Hier erscheint der Fortschritt, wenn Sie die Einrichtung ändern oder das Zertifikat erneuern.'
        : 'Noch keine Einrichtung gestartet.';
      list.replaceChildren();
      msg.hidden = true;
      return;
    }
    const who = job.admin ? `Angemeldet: ${job.admin}` : `Gestartet von ${job.startedBy}`;
    $('#setup-summary').textContent = `${who} · ${fmtDate(job.startedAt)}`;
    list.replaceChildren(...job.steps.map(st => el('li', { class: st.state.toLowerCase() },
      el('div', { class: 'si' }),
      el('div', {}, el('strong', {}, st.title), st.detail ? el('span', {}, st.detail) : null))));
    msg.hidden = !job.message;
    msg.className = 'banner' + (job.state === 'Failed' ? ' banner-error' : '');
    msg.textContent = job.message || '';
    if (state.lastJobState === 'Running' && job.state !== 'Running') {
      loadStatus();
      if (!state.settingsDirty) loadSettings();
    }
    state.lastJobState = job.state;
  } catch (e) {
    showGlobalError(e.message);
  }
}

function applySetupDefaults(d) {
  const form = $('#form-setup');
  form.groupAddress.value = d.groupAddress || '';
  form.groupMode.value = d.allMailboxes ? 'all' : 'existing';
  form.allowLargeMessages.checked = !!d.allowLargeMessages;
  form.sendingMailbox.value = d.sendingMailbox || '';
  updateSetupFields();
}

// Verbunden: Karte mit dem Stand und zwei Aktionen. Nicht verbunden oder „Einrichtung ändern“: das Formular.
function renderSetupMode(s) {
  const c = s.current;
  const connected = !!c;
  $('#setup-connected').hidden = !connected || state.setupEditing;
  $('#setup-form-wrap').hidden = connected && !state.setupEditing;
  $('#btn-setup-cancel').hidden = !connected;
  $('#setup-form-kicker').textContent = connected ? 'Änderung' : 'Einrichtung';
  $('#setup-form-title').textContent = connected ? 'Einrichtung ändern' : 'Mit Microsoft 365 verbinden';
  $('#btn-setup').textContent = connected ? 'Bei Microsoft 365 anmelden und Änderung übernehmen' : 'Bei Microsoft 365 anmelden und einrichten';
  const intro = $('#setup-form-intro');
  intro.dataset.first ??= intro.textContent;
  intro.textContent = connected
    ? 'Wählen Sie, was sich ändern soll: Absender, Versandpostfach und große Mails. Nach der Anmeldung passt das Tool nur die Rechte in Exchange an; Anwendung und Zertifikat bleiben, wie sie sind. Nicht mehr benötigte Rechte werden entfernt.'
    : intro.dataset.first;
  if (!connected) return;

  const cert = c.certificate || {};
  const days = cert.notAfter ? Math.floor((new Date(cert.notAfter) - Date.now()) / 86400000) : null;
  const certText = cert.problem ? cert.problem : `gültig bis ${fmtDay(cert.notAfter)}` + (days !== null && days < 60 ? ` (noch ${days} Tage)` : '');
  const rights = c.largeMessages ? 'Mail.Send, Mail.ReadWrite (große Mails)' : 'Mail.Send';
  const facts = [
    ['Mandant', c.tenantId],
    ['Anwendung', c.clientId],
    ['Anmeldezertifikat', certText, !!cert.problem || (days !== null && days < 60)],
    ['Absender', c.allMailboxes ? 'alle Postfächer (keine Begrenzung)' : (c.senderGroup ? `Gruppe ${c.senderGroup}` : 'unbekannt (mit dem Skript eingerichtet?)'), c.allMailboxes],
    ['Rechte (Exchange-RBAC)', rights + (c.allMailboxes ? ', für alle Postfächer' : ', nur für die Gruppe'), c.allMailboxes && c.largeMessages],
    ['Versandpostfach', c.sendingMailbox || 'keins (Verteilerlisten können nicht senden)'],
  ];
  $('#setup-facts').replaceChildren(...facts.flatMap(([k, v, warn]) => [el('dt', {}, k), el('dd', warn ? { class: 'warn' } : {}, v)]));
}

function startSetupEdit(editing) {
  state.setupEditing = editing;
  $('#setup-errors').hidden = true;
  if (!editing) loadSetup();
  else {
    $('#setup-connected').hidden = true;
    $('#setup-form-wrap').hidden = false;
    $('#form-setup').scrollIntoView({ behavior: 'smooth', block: 'start' });
  }
}

// Nur das Zertifikat tauschen: gleiche Absender und Rechte wie eingerichtet.
async function renewCertificate(btn) {
  const c = state.setupCurrent;
  const errBox = $('#setup-renew-errors');
  errBox.hidden = true;
  if (!c) return;
  btn.disabled = true;
  try {
    const r = await api('/api/setup/start', { method: 'POST', body: {
      allMailboxes: !!c.allMailboxes,
      groupAddress: c.allMailboxes ? '' : (c.senderGroup || ''),
      createGroup: false, groupName: '', members: [],
      allowLargeMessages: !!c.largeMessages,
      sendingMailbox: null, sendAsAddresses: [],
      renewCertificate: true,
      removeSetupApp: $('#form-setup').removeSetupApp.checked,
    } });
    const target = new URL(r.authorizeUrl);
    if (target.protocol !== 'https:') throw new Error('Unerwartete Anmeldeadresse.');
    location.assign(target.href);
  } catch (e) {
    const errors = e.data && e.data.errors ? e.data.errors : [e.message];
    errBox.replaceChildren(el('strong', {}, 'Zertifikat erneuern geht so nicht:'), el('ul', {}, ...errors.map(x => el('li', {}, x))),
      el('span', {}, 'Bitte „Einrichtung ändern“ verwenden.'));
    errBox.hidden = false;
    btn.disabled = false;
  }
}

function updateSetupFields() {
  const form = $('#form-setup');
  const mode = form.groupMode.value;
  $('#setup-new-group').hidden = mode !== 'new';
  $('#setup-group-address').hidden = mode === 'all';
  $('#setup-all-mailboxes').hidden = mode !== 'all';
  $('#setup-all-large').hidden = !form.allowLargeMessages.checked;
}

async function startSetup(form) {
  const errBox = $('#setup-errors');
  const btn = $('#btn-setup');
  btn.disabled = true;
  errBox.hidden = true;
  try {
    const isNew = form.groupMode.value === 'new';
    const all = form.groupMode.value === 'all';
    const r = await api('/api/setup/start', { method: 'POST', body: {
      allMailboxes: all,
      groupAddress: all ? '' : form.groupAddress.value.trim(),
      createGroup: isNew,
      groupName: isNew ? form.groupName.value.trim() : '',
      members: isNew ? lines(form.members.value) : [],
      allowLargeMessages: form.allowLargeMessages.checked,
      sendingMailbox: form.sendingMailbox.value.trim(),
      sendAsAddresses: lines(form.sendAsAddresses.value),
      renewCertificate: false,
      removeSetupApp: form.removeSetupApp.checked,
    } });
    // Nur zu einer https-Anmeldeseite weiterleiten.
    const target = new URL(r.authorizeUrl);
    if (target.protocol !== 'https:') throw new Error('Unerwartete Anmeldeadresse.');
    location.assign(target.href);
  } catch (e) {
    const errors = e.data && e.data.errors ? e.data.errors : [e.message];
    errBox.replaceChildren(el('strong', {}, 'Bitte prüfen:'), el('ul', {}, ...errors.map(x => el('li', {}, x))));
    errBox.hidden = false;
    btn.disabled = false;
  }
}

// ---------- Start ----------
document.addEventListener('DOMContentLoaded', () => {
  $$('.tabs button').forEach(b => b.addEventListener('click', () => activateTab(b.dataset.tab)));
  $('#btn-test-connection').addEventListener('click', e => testConnection(e.currentTarget));
  $('#form-test-mail').addEventListener('submit', e => { e.preventDefault(); sendTestMail(e.currentTarget); });
  $('#form-settings').addEventListener('submit', e => { e.preventDefault(); saveSettings(e.currentTarget); });
  $('#form-settings').addEventListener('change', updateDependentFields);
  $('#form-settings').addEventListener('input', () => (state.settingsDirty = true));
  $('#btn-settings-reset').addEventListener('click', () => { $('#settings-errors').hidden = true; loadSettings(); });
  $('#log-only-problems').addEventListener('change', () => loadLog(true));
  $('#form-setup').addEventListener('submit', e => { e.preventDefault(); startSetup(e.currentTarget); });
  $('#form-setup').addEventListener('change', updateSetupFields);
  $('#btn-setup-change').addEventListener('click', () => startSetupEdit(true));
  $('#btn-setup-cancel').addEventListener('click', () => { applySetupDefaults({
    groupAddress: state.setupCurrent?.senderGroup, allMailboxes: state.setupCurrent?.allMailboxes, allowLargeMessages: state.setupCurrent?.largeMessages }); startSetupEdit(false); });
  $('#btn-setup-renew').addEventListener('click', e => renewCertificate(e.currentTarget));

  const initial = location.hash.slice(1);
  loadStatus();
  loadSettings();
  if (['uebersicht', 'm365', 'einstellungen', 'warteschlange', 'protokoll'].includes(initial)) activateTab(initial);

  setInterval(() => {
    if (document.hidden) return;
    loadStatus();
    if (state.activeTab === 'warteschlange') loadQueue();
    if (state.activeTab === 'protokoll') loadLog(false);
    if (state.activeTab === 'm365') loadSetup();
  }, 3000);
});
