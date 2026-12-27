function buildDefaultTiles(ctx) {
  const tagLaunch = ctx.t('tagLaunch');
  const tagOpen = ctx.t('tagOpen');
  const tagCopy = ctx.t('tagCopy');
  return [
    {
      id: 'd-snip',
      group: 'daily',
      kind: 'open',
      icon: '✂️',
      title: ctx.t('dSnipTitle'),
      subtitle: ctx.t('dSnipSub'),
      tag: tagLaunch,
      tone: 'cyan',
      body: 'ms-screenclip:',
    },
    {
      id: 'd-dl',
      group: 'daily',
      kind: 'open',
      icon: '📂',
      title: ctx.t('dDlTitle'),
      subtitle: ctx.t('dDlSub'),
      tag: tagOpen,
      tone: 'accent',
      body: 'downloads',
    },
    {
      id: 'd-calc',
      group: 'daily',
      kind: 'open',
      icon: '🧮',
      title: ctx.t('dCalcTitle'),
      subtitle: ctx.t('dCalcSub'),
      tag: tagLaunch,
      tone: 'emerald',
      body: 'ms-calculator:',
    },
    {
      id: 'd-docs',
      group: 'daily',
      kind: 'open',
      icon: '📄',
      title: ctx.t('dDocsTitle'),
      subtitle: ctx.t('dDocsSub'),
      tag: tagOpen,
      tone: 'violet',
      body: 'documents',
    },
    {
      id: 'd-tax',
      group: 'daily',
      kind: 'copy',
      icon: '🧾',
      title: ctx.t('dTaxTitle'),
      subtitle: ctx.t('dTaxSub'),
      tag: tagCopy,
      tone: 'warning',
      body: ctx.t('dTaxBody'),
    },
    {
      id: 'd-mail',
      group: 'daily',
      kind: 'copy',
      icon: '✉️',
      title: ctx.t('dMailTitle'),
      subtitle: ctx.t('dMailSub'),
      tag: tagCopy,
      tone: 'subtle',
      body: 'contact@example.com',
    },
    {
      id: 'p-1',
      group: 'phrases',
      kind: 'copy',
      icon: '🧾',
      title: ctx.t('p1Title'),
      subtitle: ctx.t('p1Sub'),
      tag: tagCopy,
      tone: 'warning',
      body: ctx.t('p1Body'),
    },
    {
      id: 'p-2',
      group: 'phrases',
      kind: 'copy',
      icon: '📍',
      title: ctx.t('p2Title'),
      subtitle: ctx.t('p2Sub'),
      tag: tagCopy,
      tone: 'emerald',
      body: ctx.t('p2Body'),
    },
    {
      id: 'p-3',
      group: 'phrases',
      kind: 'copy',
      icon: '💬',
      title: ctx.t('p3Title'),
      subtitle: ctx.t('p3Sub'),
      tag: tagCopy,
      tone: 'cyan',
      body: ctx.t('p3Body'),
    },
    {
      id: 'p-4',
      group: 'phrases',
      kind: 'copy',
      icon: '📹',
      title: ctx.t('p4Title'),
      subtitle: ctx.t('p4Sub'),
      tag: tagCopy,
      tone: 'accent',
      body: ctx.t('p4Body'),
    },
    {
      id: 'p-5',
      group: 'phrases',
      kind: 'copy',
      icon: '📱',
      title: ctx.t('p5Title'),
      subtitle: ctx.t('p5Sub'),
      tag: tagCopy,
      tone: 'violet',
      body: ctx.t('p5Body'),
    },
    {
      id: 'p-6',
      group: 'phrases',
      kind: 'copy',
      icon: '✒️',
      title: ctx.t('p6Title'),
      subtitle: ctx.t('p6Sub'),
      tag: tagCopy,
      tone: 'subtle',
      body: ctx.t('p6Body'),
    },
    {
      id: 'dev-1',
      group: 'dev',
      kind: 'copy',
      icon: '🌿',
      title: ctx.t('dev1Title'),
      subtitle: 'git status -sb',
      tag: 'Git',
      tone: 'cyan',
      body: 'git status -sb',
    },
    {
      id: 'dev-2',
      group: 'dev',
      kind: 'copy',
      icon: '🔄',
      title: ctx.t('dev2Title'),
      subtitle: 'git pull --rebase',
      tag: 'Git',
      tone: 'cyan',
      body: 'git pull --rebase',
    },
    {
      id: 'dev-3',
      group: 'dev',
      kind: 'copy',
      icon: '📜',
      title: ctx.t('dev3Title'),
      subtitle: 'git log --oneline -15',
      tag: 'Git',
      tone: 'accent',
      body: 'git log --oneline -15',
    },
    {
      id: 'dev-4',
      group: 'dev',
      kind: 'copy',
      icon: '🐳',
      title: ctx.t('dev4Title'),
      subtitle: 'docker compose ps',
      tag: 'Docker',
      tone: 'emerald',
      body: 'docker compose ps',
    },
    {
      id: 'dev-5',
      group: 'dev',
      kind: 'copy',
      icon: '📦',
      title: ctx.t('dev5Title'),
      subtitle: 'npm run dev',
      tag: 'npm',
      tone: 'warning',
      body: 'npm run dev',
    },
    {
      id: 'dev-6',
      group: 'dev',
      kind: 'copy',
      icon: '⚙️',
      title: ctx.t('dev6Title'),
      subtitle: 'dotnet build --no-restore',
      tag: '.NET',
      tone: 'violet',
      body: 'dotnet build --no-restore',
    },
  ];
}

const groups = ['daily', 'phrases', 'dev'];
const capacity = 100;
const flag = value => value === true || value === 'true';
const groupOf = value => groups.includes(value) ? value : 'daily';
const targetId = ctx => String(ctx.args.id || ctx.event.arg || ctx.event.item?.id || '');

function getBin(state) {
  try {
    const removed = JSON.parse(state.deletedJson || '[]');
    return Array.isArray(removed) ? removed.filter(x => x?.item?.id).slice(-5) : [];
  } catch (_) {
    return [];
  }
}

function resetSearch(state) {
  state.searching = false;
  state.query = '';
  state.onlyPinned = false;
}

function resetEditor(state, group) {
  state.editingId = '';
  state.draftTitle = '';
  state.draftSubtitle = '';
  state.draftKind = 'copy';
  state.draftBody = '';
  state.draftGroup = groupOf(group);
  state.draftPinned = false;
  state.draftDynamic = false;
  state.editorError = '';
}

function feedback(ctx, key, item) {
  const state = ctx.state;
  state.lastActionTag = key ? ctx.t(key) : '';
  state.lastFeedback = item?.title || '';
  state.lastUsed = key === 'doneCopiedPrefix' || key === 'doneOpenedPrefix' ? item?.id || '' : '';
}

function groupLabel(ctx, group) {
  return ctx.t(group === 'dev' ? 'tabDev' : group === 'phrases' ? 'tabPhrases' : 'tabDaily');
}

function visibleTiles(ctx, rows) {
  const state = ctx.state;
  const searching = flag(state.searching);
  const terms = String(state.query || '').trim().toLowerCase().split(/\s+/).filter(Boolean);
  const pinned = [];
  const regular = [];
  for (const item of rows) {
    const group = groupOf(item.group);
    const isPinned = flag(item.pinned);
    if (searching) {
      if (flag(state.onlyPinned) && !isPinned) continue;
      if (terms.length) {
        const haystack = [item.title, item.subtitle, item.tag, item.body, groupLabel(ctx, group)].join(' ').toLowerCase();
        if (!terms.every(q => haystack.includes(q))) continue;
      }
    } else if (group !== state.group) continue;
    const open = item.kind === 'open';
    const used = item.id === state.lastUsed;
    const editing = flag(state.managing);
    // Project just the visible metadata. Look up the original text by id at activation.
    const tile = {
      id: item.id,
      title: item.title,
      subtitle: item.subtitle,
      showTag: String(item.subtitle || '').length <= 10,
      icon: item.icon || (open ? '🚀' : '📄'),
      kind: item.kind,
      pinned: isPinned,
      tone: editing ? 'accent' : used ? 'emerald' : isPinned ? 'violet' : item.tone || 'subtle',
      tag: editing ? ctx.t('ctxEdit') : used ? state.lastActionTag
        : searching ? groupLabel(ctx, group) : item.tag || ctx.t(open ? 'tagOpen' : 'tagCopy'),
      surface: used ? 'success' : isPinned ? 'accent' : 'default',
      glyph: editing ? 'edit' : used ? 'check' : isPinned ? 'pin' : '',
      menuPin: ctx.t(isPinned ? 'unpin' : 'pin')
    };
    (isPinned ? pinned : regular).push(tile);
  }
  return pinned.concat(regular);
}

function syncComputed(ctx) {
  const rows = ctx.collections.get('snippets');
  const state = ctx.state;
  const c = ctx.computed;
  const deleted = getBin(state);
  const pinned = rows.find(row => groupOf(row.group) === state.group && flag(row.pinned));
  const groupSize = rows.filter(row => groupOf(row.group) === state.group).length;
  const fmt = ctx.t('capsuleBadgeFmt');
  c.tiles = visibleTiles(ctx, rows);
  c.countLabel = fmt.replace('{0}', String(c.tiles.length));
  c.capsuleBadge = fmt.replace('{0}', String(groupSize));
  c.capsuleSummary = pinned ? pinned.title : ctx.t('capsuleIdleSummary');
  c.capsuleActionTip = pinned ? ctx.t(pinned.kind === 'open' ? 'ctxRunOpen' : 'ctxRunCopy') + ' · ' + pinned.title : ctx.t('capsuleActionTip');
  c.capsuleIcon = pinned ? (pinned.kind === 'open' ? 'open' : 'copy') : 'expand';
  c.canUndo = deleted.length > 0;
  c.undoTitle = deleted.length ? deleted[deleted.length - 1].item.title : '';
  c.emptyTitle = ctx.t(flag(state.searching) ? 'noResults' : 'emptySnippets');
  c.showFooter = flag(ctx.settings.showHint ?? true) || c.canUndo || flag(state.managing) || flag(state.searching);
  c.hint = flag(state.managing) ? ctx.t('manageHint') :
    flag(state.searching) ? ctx.t(c.tiles.length === 1 ? 'enterHint' : 'searchHint') : ctx.t('gridHint');
  c.pinLabel = ctx.t(flag(state.draftPinned) ? 'unpin' : 'pin');
  c.saveTip = ctx.t('saveBtn') + '   Ctrl + Enter';
  c.canRestore = buildDefaultTiles(ctx).some(example => !rows.some(row => row.id === example.id));
  c.activationBody = '';
  c.activationKind = '';
  c.activationId = '';
}

export function onInit(ctx) {
  const existing = ctx.collections.get('snippets');
  if (!existing.length && !flag(ctx.state.seeded)) {
    ctx.collections.set('snippets', buildDefaultTiles(ctx));
  }
  const state = ctx.state;
  state.seeded = true;
  state.group = groupOf(state.group);
  if (!state.draftKind) state.draftKind = 'copy';
  // The native host also runs onInit while typing. Only reset transient UI
  // on the first invocation of a newly opened widget.
  if (!ctx.computed.ready) {
    state.managing = false;
    resetSearch(state);
    feedback(ctx);
    ctx.computed.ready = true;
  }
  syncComputed(ctx);
}

export function setGroup(ctx) {
  const group = groupOf(ctx.args.group);
  ctx.state.group = group;
  ctx.state.draftGroup = group;
  resetSearch(ctx.state);
  feedback(ctx);
  syncComputed(ctx);
}

export function toggleSearch(ctx) {
  if (flag(ctx.state.searching)) resetSearch(ctx.state);
  else ctx.state.searching = true;
  feedback(ctx);
  syncComputed(ctx);
}

export function toggleManage(ctx) {
  ctx.state.managing = !flag(ctx.state.managing);
  feedback(ctx);
  syncComputed(ctx);
}

export function togglePinnedFilter(ctx) {
  ctx.state.onlyPinned = !flag(ctx.state.onlyPinned);
  feedback(ctx);
  syncComputed(ctx);
}

export function searchChanged(ctx) {
  feedback(ctx);
  syncComputed(ctx);
}

function openEditor(ctx, item, duplicate) {
  const state = ctx.state;
  resetEditor(state, item?.group || state.group);
  if (item) {
    state.editingId = duplicate ? '' : item.id;
    state.draftTitle = item.title;
    state.draftSubtitle = item.subtitle;
    state.draftKind = item.kind;
    state.draftBody = item.body;
    state.draftPinned = !duplicate && flag(item.pinned);
    state.draftDynamic = flag(item.dynamic);
  }
  syncComputed(ctx);
  ctx.dispatch({ type: 'popover.open', popoverId: 'addSnippetPop' });
}

export function beginSnippet(ctx) {
  const id = targetId(ctx);
  const item = id && ctx.collections.get('snippets').find(row => row.id === id);
  if (id && !item) return;
  openEditor(ctx, item, flag(ctx.args.duplicate));
}

export function cancelSnippet(ctx) {
  resetEditor(ctx.state, ctx.state.group);
  syncComputed(ctx);
  ctx.dispatch({ type: 'popover.close', popoverId: 'addSnippetPop' });
}

export function toggleDraftPin(ctx) {
  ctx.state.draftPinned = !flag(ctx.state.draftPinned);
  ctx.computed.pinLabel = ctx.t(flag(ctx.state.draftPinned) ? 'unpin' : 'pin');
}

export function draftChanged(ctx) {
  ctx.state.editorError = '';
}

function validTarget(body) {
  if (/[\r\n]/.test(body)) return false;
  if (/^(?:shell:)?(?:downloads|desktop|documents|pictures|videos|music)$/i.test(body)) return true;
  if (/^(?:home|userprofile|shell:personal|shell:mypictures)$/i.test(body)) return true;
  if (/^[a-z]:[\\/]/i.test(body)) return true;
  if (/^https?:\/\/[^/?#\s]+(?:[/?#]\S*)?$/i.test(body)) return true;
  return /^(?:ms-screenclip|ms-calculator|ms-clock|ms-paint|ms-todo|vscode|vscode-insiders|cursor|windsurf|trae|obsidian|notion|raycast|steam):/i.test(body);
}

function shorten(text, length) {
  const flat = String(text || '').replace(/\s+/g, ' ').trim();
  const chars = Array.from(flat.slice(0, length * 2 + 2));
  return chars.length > length ? chars.slice(0, length).join('') + '…' : flat;
}

// A QuickJS collection mutation returns all rows, not only the changed tile.
// Reserve space for the projected view, metadata and the bound editor values
// before writing, so an oversized save can return a recoverable validation error.
function fitsGrid(rows, additions, replacedId = '') {
  let total = 0;
  for (const row of rows.concat(additions)) {
    if (replacedId && row.id === replacedId) continue;
    const data = JSON.stringify([row, row.title, row.subtitle]);
    const nonAscii = data.length - data.replace(/[^\x00-\x7f]+/g, '').length;
    total += 320 + data.length + 2 * nonAscii;
    if (total > 440 * 1024) return false;
  }
  return true;
}

export function addSnippet(ctx) {
  const state = ctx.state;
  const editingId = String(state.editingId || '');
  const rows = ctx.collections.get('snippets');
  const original = editingId ? rows.find(row => row.id === editingId) : null;
  const isOpen = state.draftKind === 'open';
  const raw = String(state.draftBody || '');
  const body = isOpen ? raw.trim() : raw;
  const reject = key => { state.editorError = ctx.t(key); };
  if (!body.trim()) return reject('requiredBody');
  if (body.length > 65536) return reject('sizeError');
  if (isOpen && !validTarget(body) && body !== original?.body) return reject('invalidTarget');
  if (editingId && !original) return reject('missingTile');
  if (!editingId && rows.length >= capacity) return reject('capacityError');
  const group = groupOf(state.draftGroup || state.group);
  const kind = isOpen ? 'open' : 'copy';
  const unchangedKind = original?.kind === kind;
  const record = {
    group, kind, body,
    title: String(state.draftTitle || '').trim() || shorten(body, 18),
    subtitle: String(state.draftSubtitle || '').trim() || shorten(body, 28),
    pinned: flag(state.draftPinned),
    dynamic: !isOpen && flag(state.draftDynamic),
    icon: unchangedKind ? original.icon : isOpen ? '🚀' : '📄',
    tag: unchangedKind ? original.tag : ctx.t(isOpen ? 'tagOpen' : 'tagCopy'),
    tone: unchangedKind ? original.tone : isOpen ? 'cyan' : 'violet'
  };
  if (!fitsGrid(rows, [record], editingId)) return reject('sizeError');
  if (editingId) ctx.collections.update('snippets', editingId, record);
  else ctx.collections.prepend('snippets', record);
  state.group = group;
  resetSearch(state);
  resetEditor(state, group);
  feedback(ctx, 'saved', record);
  syncComputed(ctx);
  ctx.dispatch({ type: 'popover.close', popoverId: 'addSnippetPop' });
}

export function togglePin(ctx) {
  const id = targetId(ctx);
  const item = ctx.collections.get('snippets').find(row => row.id === id);
  if (!item) return;
  const pinned = !flag(item.pinned);
  ctx.collections.update('snippets', id, { pinned });
  feedback(ctx, pinned ? 'pinned' : 'unpinned', item);
  syncComputed(ctx);
}

export function removeSnippet(ctx) {
  const fromEditor = flag(ctx.args.editor);
  const id = fromEditor ? ctx.state.editingId : targetId(ctx);
  if (!id) return;
  const rows = ctx.collections.get('snippets');
  const index = rows.findIndex(row => row.id === id);
  if (index < 0) return;
  const removed = getBin(ctx.state);
  removed.push({ index, item: rows[index] });
  ctx.state.deletedJson = JSON.stringify(removed.slice(-5));
  ctx.collections.remove('snippets', id);
  if (fromEditor) {
    resetEditor(ctx.state, ctx.state.group);
    ctx.dispatch({ type: 'popover.close', popoverId: 'addSnippetPop' });
  }
  feedback(ctx);
  syncComputed(ctx);
}

export function undoDelete(ctx) {
  const deleted = getBin(ctx.state);
  const last = deleted.pop();
  if (!last) return;
  const rows = ctx.collections.get('snippets');
  if (rows.length >= capacity) {
    ctx.ui.toast(ctx.t('capacityError'), 'warning');
    return;
  }
  if (!rows.some(item => item.id === last.item.id)) {
    if (!fitsGrid(rows, [last.item])) {
      ctx.ui.toast(ctx.t('sizeError'), 'warning');
      return;
    }
    rows.splice(Math.max(0, last.index), 0, last.item);
    ctx.collections.set('snippets', rows);
  }
  ctx.state.deletedJson = JSON.stringify(deleted);
  ctx.state.group = groupOf(last.item.group);
  resetSearch(ctx.state);
  feedback(ctx, 'restored', last.item);
  syncComputed(ctx);
}

export function dismissUndo(ctx) {
  ctx.state.deletedJson = '[]';
  syncComputed(ctx);
}

export function resetSnippets(ctx) {
  const existing = ctx.collections.get('snippets');
  const ids = new Set(existing.map(row => row.id));
  const missing = buildDefaultTiles(ctx).filter(row => !ids.has(row.id));
  if (existing.length + missing.length > capacity) {
    ctx.ui.toast(ctx.t('capacityError'), 'warning');
    return;
  }
  // Only add missing examples. Never replace user-created tiles or edited examples.
  const removed = getBin(ctx.state);
  const restored = missing.map(row => removed.find(x => x.item.id === row.id)?.item || row);
  if (!fitsGrid(existing, restored)) {
    ctx.ui.toast(ctx.t('sizeError'), 'warning');
    return;
  }
  if (restored.length) ctx.collections.append('snippets', restored);
  ctx.state.deletedJson = JSON.stringify(removed.filter(x => !missing.some(row => row.id === x.item.id)));
  ctx.state.seeded = true;
  resetSearch(ctx.state);
  ctx.state.managing = false;
  feedback(ctx);
  syncComputed(ctx);
  ctx.ui.toast(ctx.t('restored'), 'success');
}

// Native launcher and clipboard actions receive the value through a binding,
// never as an expression constructed from user text. Their success-only "then"
// chain is responsible for showing the checkmark and updating the footer.
export function prepareSnippet(ctx) {
  const state = ctx.state;
  const c = ctx.computed;
  c.activationBody = '';
  c.activationKind = '';
  c.activationId = '';
  const rows = ctx.collections.get('snippets');
  const mode = ctx.args.mode || '';
  let item;
  if (mode === 'capsule') {
    item = rows.find(row => groupOf(row.group) === state.group && flag(row.pinned));
    if (!item) item = { kind: 'open', id: '', body: 'ms-screenclip:' };
  } else if (mode === 'search') {
    if (!flag(state.searching) || !String(state.query || '').trim()) return;
    const matches = visibleTiles(ctx, rows);
    if (matches.length !== 1) return;
    item = rows.find(row => row.id === matches[0].id);
  } else item = rows.find(row => row.id === targetId(ctx));
  if (!item) return;
  if (flag(state.managing) && mode !== 'capsule' && mode !== 'run') {
    openEditor(ctx, item, false);
    return;
  }
  const body = String(item.body || '');
  if (!body.trim()) return;
  const open = item.kind === 'open';
  c.activationBody = !open && flag(item.dynamic)
    ? body.replace(/\{date\}/g, ctx.env.isoDate).replace(/\{time\}/g, String(ctx.env.time).slice(0, 5))
    : body;
  c.activationId = item.id;
  c.activationKind = open ? 'open' : 'copy';
}

export function markUsed(ctx) {
  const id = ctx.computed.activationId;
  const item = ctx.collections.get('snippets').find(row => row.id === id);
  if (item) feedback(ctx, item.kind === 'open' ? 'doneOpenedPrefix' : 'doneCopiedPrefix', item);
  syncComputed(ctx);
}
