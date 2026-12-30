const ALL_CHANNELS = [
  { id: 'news', url: 'https://www.chinanews.com.cn/rss/scroll-news.xml', shortKey: 'chNewsShort', fullKey: 'chNewsFull', fallbackShort: 'Top', fallbackFull: 'Top Stories' },
  { id: 'finance', url: 'https://www.chinanews.com.cn/rss/finance.xml', shortKey: 'chFinanceShort', fullKey: 'chFinanceFull', fallbackShort: 'Biz', fallbackFull: 'Business' },
  { id: 'sspai', url: 'https://sspai.com/feed', shortKey: 'chLifeShort', fullKey: 'chLifeFull', fallbackShort: 'Life', fallbackFull: 'SSPai' },
  { id: 'trend', url: 'https://www.ifanr.com/feed', shortKey: 'chTrendShort', fullKey: 'chTrendFull', fallbackShort: 'Trends', fallbackFull: 'Trends' },
  { id: 'ithome', url: 'https://www.ithome.com/rss/', shortKey: 'chDigitalShort', fullKey: 'chDigitalFull', fallbackShort: 'Tech', fallbackFull: 'ITHome' },
  { id: 'hn', url: 'https://hnrss.org/frontpage', shortKey: 'chHnShort', fullTitle: 'Hacker News', fallbackShort: 'HN', fallbackFull: 'Hacker News' },
  { id: 'techcrunch', url: 'https://techcrunch.com/feed/', shortKey: 'chTcShort', fullTitle: 'TechCrunch', fallbackShort: 'TC', fallbackFull: 'TechCrunch' },
  { id: 'verge', url: 'https://www.theverge.com/rss/index.xml', shortKey: 'chVergeShort', fullTitle: 'The Verge', fallbackShort: 'Verge', fallbackFull: 'The Verge' },
  { id: 'github', url: 'https://github.blog/feed/', shortKey: 'chGithubShort', fullTitle: 'GitHub Blog', fallbackShort: 'GitHub', fallbackFull: 'GitHub Blog' }
];

const LEGACY_HUXIU = { id: 'huxiu', url: 'https://rss.huxiu.com/' };
const ZH_SLOT_IDS = ['news', 'finance', 'sspai', 'trend', 'ithome'];
const GLOBAL_SLOT_IDS = ['hn', 'techcrunch', 'verge', 'sspai', 'github'];

const CUSTOM_CH = {
  id: 'custom',
  url: '',
  shortKey: 'chCustomShort',
  fallbackShort: 'Custom',
  fallbackFull: 'Custom'
};

function t(ctx, key, fallback) {
  if (ctx && typeof ctx.t === 'function') {
    const res = ctx.t(key, fallback || '');
    if (res) return String(res);
  }
  return fallback || '';
}

function isChineseHostLocale(ctx) {
  const loc = String((ctx && ctx.env && ctx.env.locale) || (ctx && ctx.locale) || '').trim().toLowerCase();
  return !loc || loc.indexOf('zh') === 0;
}

function findChannelById(id) {
  const target = String(id || '').trim().toLowerCase();
  if (target === 'custom') return CUSTOM_CH;
  if (target === LEGACY_HUXIU.id) return LEGACY_HUXIU;
  for (let i = 0; i < ALL_CHANNELS.length; i++) {
    if (ALL_CHANNELS[i].id === target) return ALL_CHANNELS[i];
  }
  return null;
}

function findChannelByUrl(url) {
  const u = String(url || '').trim().toLowerCase().replace(/\/+$/, '');
  if (!u) return null;
  if (u + '/' === LEGACY_HUXIU.url) return LEGACY_HUXIU;
  for (let i = 0; i < ALL_CHANNELS.length; i++) {
    const candidate = ALL_CHANNELS[i].url.toLowerCase().replace(/\/+$/, '');
    if (candidate === u) return ALL_CHANNELS[i];
  }
  return null;
}

function resolveChannelShort(ctx, ch) {
  if (!ch) return '';
  if (ch.id === 'huxiu') return 'Huxiu';
  if (ch.id === 'news') return t(ctx, 'chNewsShort', 'Top');
  if (ch.id === 'finance') return t(ctx, 'chFinanceShort', 'Biz');
  if (ch.id === 'sspai') return t(ctx, 'chLifeShort', 'Life');
  if (ch.id === 'trend') return t(ctx, 'chTrendShort', 'Trends');
  if (ch.id === 'ithome') return t(ctx, 'chDigitalShort', 'Tech');
  if (ch.id === 'hn') return t(ctx, 'chHnShort', 'HN');
  if (ch.id === 'techcrunch') return t(ctx, 'chTcShort', 'TC');
  if (ch.id === 'verge') return t(ctx, 'chVergeShort', 'Verge');
  if (ch.id === 'github') return t(ctx, 'chGithubShort', 'GitHub');
  if (ch.id === 'custom') return t(ctx, 'chCustomShort', 'Custom');
  return ch.fallbackShort || ch.id;
}

function resolveChannelFullTitle(ctx, ch) {
  if (!ch) return '';
  if (ch.fullTitle) return ch.fullTitle;
  if (ch.id === 'huxiu') return ctx.t('legacyHuxiu');
  if (ch.id === 'news') return t(ctx, 'chNewsFull', 'Top Stories');
  if (ch.id === 'finance') return t(ctx, 'chFinanceFull', 'Business');
  if (ch.id === 'sspai') return t(ctx, 'chLifeFull', 'SSPai');
  if (ch.id === 'trend') return t(ctx, 'chTrendFull', 'Trends');
  if (ch.id === 'ithome') return t(ctx, 'chDigitalFull', 'ITHome');
  if (ch.id === 'custom') return t(ctx, 'chCustomShort', 'Custom');
  return ch.fallbackFull || ch.id;
}

function resolvePresetChannel(settings) {
  const presetRaw = String((settings && settings.presetFeed) || 'auto').trim();
  if (!presetRaw || presetRaw === 'auto' || presetRaw === 'custom') return null;
  return findChannelByUrl(presetRaw) || findChannelById(presetRaw);
}

function resolveChannelBar(ctx, isZh, activeId) {
  const slotIds = (isZh ? ZH_SLOT_IDS : GLOBAL_SLOT_IDS).slice();
  const presetCh = resolvePresetChannel(ctx && ctx.settings);
  if (activeId && activeId !== 'custom' && !slotIds.includes(activeId)) {
    slotIds[4] = activeId;
  } else if (presetCh && !slotIds.includes(presetCh.id) && activeId !== slotIds[4]) {
    slotIds[4] = presetCh.id;
  }
  return slotIds;
}

function resolveActiveContext(ctx) {
  const isZh = isChineseHostLocale(ctx);
  const baseSlots = isZh ? ZH_SLOT_IDS : GLOBAL_SLOT_IDS;
  const defaultId = baseSlots[0];
  const customUrl = String((ctx.settings && ctx.settings.feedUrl) || '').trim();
  const hasCustomFeed = customUrl.length > 0;
  const presetCh = resolvePresetChannel(ctx && ctx.settings);

  let activeKey = String((ctx.state && ctx.state.activeChannelKey) || '').trim().toLowerCase();
  if (!activeKey || activeKey === 'auto') {
    activeKey = presetCh ? presetCh.id : defaultId;
  }


  let ch = findChannelById(activeKey);
  if (!ch) {
    activeKey = presetCh ? presetCh.id : defaultId;
    ch = findChannelById(activeKey) || ALL_CHANNELS[0];
  }

  const slotIds = resolveChannelBar(ctx, isZh, ch.id);
  const feedUrl = ch.id === 'custom' ? webAddress(customUrl) : ch.url;
  let activeSlot = ch.id === 'custom' ? 'custom' : '';
  if (!activeSlot) {
    const idx = slotIds.indexOf(ch.id);
    activeSlot = idx >= 0 ? ('slot' + idx) : 'slot0';
  }

  return {
    isZh: isZh,
    slotIds: slotIds,
    hasCustomFeed: hasCustomFeed,
    activeKey: ch.id,
    ch: ch,
    feedUrl: feedUrl,
    activeSlot: activeSlot
  };
}

function decodeHtmlEntities(str) {
  if (!str) return '';
  return String(str)
    .replace(/&#124;/g, '\uff5c')
    .replace(/&#39;|&apos;/g, "'")
    .replace(/&quot;/g, '"')
    .replace(/&amp;/g, '&')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&nbsp;/g, ' ')
    .replace(/\s+/g, ' ')
    .trim();
}

function cleanEditorialSummary(raw) {
  let s = decodeHtmlEntities(raw);
  if (!s) return '';
  s = s.replace(/^\u4e2d\u65b0[\u793e\u7f51][^\s\uff09)]{1,16}\d{1,2}\u6708\d{1,2}\u65e5\u7535\s*(\([^)]*\)|\uff08[^\uff09]*\uff09)?\s*/g, '');
  s = s.replace(/^\u672c\u6587\u6765\u81ea\u5fae\u4fe1\u516c\u4f17\u53f7[\uff1a:][^\u3002\uff0c,\n]*([\uff0c,]\s*(\u4f5c\u8005|\u9898\u56fe\u6765\u81ea|\u7f16\u8f91)[\uff1a:][^\u3002\uff0c,\n]*)*[\u3002\uff0c,\s]*/g, '');
  return s.trim();
}

function formatShortTime(rawPub) {
  const s = String(rawPub || '').trim();
  if (!s) return '';
  if (/^\d{2}-\d{2} \d{2}:\d{2}$/.test(s)) return s.slice(0, 5);
  const hm = /(\d{2}:\d{2})/.exec(s);
  if (hm) return hm[1];
  return s.slice(0, 10);
}

function getSampleSpec(ctx, idx) {
  const url = '';
  if (idx === 0) {
    return {
      id: 'sample-0',
      title: t(ctx, 'sample0Title', 'Seasonal Travel and Everyday Retail Demand Continue to Grow'),
      summary: t(ctx, 'sample0Summary', 'Consumer trade-in programs and cultural tourism initiatives boost weekend travel.'),
      url: url,
      publishedAt: '08:25',
      author: t(ctx, 'sample0Author', 'Briefing'),
      category: t(ctx, 'sample0Cat', 'Economy')
    };
  }
  if (idx === 1) {
    return {
      id: 'sample-1',
      title: t(ctx, 'sample1Title', 'Energy-Efficient Smart Home Appliances Lead New Household Upgrades'),
      summary: t(ctx, 'sample1Summary', 'Practical, quiet everyday home devices gain wide adoption among families.'),
      url: url,
      publishedAt: '08:12',
      author: t(ctx, 'sample1Author', 'Business'),
      category: t(ctx, 'sample1Cat', 'Markets')
    };
  }
  if (idx === 2) {
    return {
      id: 'sample-2',
      title: t(ctx, 'sample2Title', 'Ten-Minute Desk Stretches That Relieve Afternoon Neck and Eye Fatigue'),
      summary: t(ctx, 'sample2Summary', 'Short movement breaks and daylight exposure help sustain steady afternoon focus.'),
      url: url,
      publishedAt: '07:50',
      author: t(ctx, 'sample2Author', 'Lifestyle'),
      category: t(ctx, 'sample2Cat', 'Wellness')
    };
  }
  if (idx === 3) {
    return {
      id: 'sample-3',
      title: t(ctx, 'sample3Title', 'Intercity Rail Lines Add Extra Weekend Trains for Short Regional Trips'),
      summary: t(ctx, 'sample3Summary', 'Faster transfers and flexible ticketing make weekend getaways smoother.'),
      url: url,
      publishedAt: '07:30',
      author: t(ctx, 'sample3Author', 'Transit'),
      category: t(ctx, 'sample3Cat', 'Cities')
    };
  }
  if (idx === 4) {
    return {
      id: 'sample-4',
      title: t(ctx, 'sample4Title', 'Cross-Device File Sharing Between PC and Phone Gets Simpler'),
      summary: t(ctx, 'sample4Summary', 'Calmer notification defaults and instant nearby sharing reduce daily friction.'),
      url: url,
      publishedAt: '07:15',
      author: t(ctx, 'sample4Author', 'Tech'),
      category: t(ctx, 'sample4Cat', 'Devices')
    };
  }
  return {
    id: 'sample-5',
    title: t(ctx, 'sample5Title', 'City Museums Extend Weekend Evening Hours for New Exhibitions'),
    summary: t(ctx, 'sample5Summary', 'Evening gallery openings and interactive guides attract steady weekend visitors.'),
    url: url,
    publishedAt: '06:58',
    author: t(ctx, 'sample5Author', 'Culture'),
    category: t(ctx, 'sample5Cat', 'Arts')
  };
}

const PAGE_SIZE = 15;
const SAVED_LIMIT = 100;
const SUBSCRIPTION_LIMIT = 12;
const READ_LIMIT = 500;

function flag(value) {
  return value === true || value === 'true' || value === '1' || value === 1;
}

function text(value) {
  return String(value ?? '').trim();
}

// The host remains authoritative for DNS, redirects and permission checks.
// Reject obvious paste errors before replacing the current subscription.
function webAddress(value) {
  const address = text(value);
  if (!address || address.length > 2048 || /[\s\\<>"\u0000-\u001f]/.test(address)) return '';
  const match = /^https?:\/\/([^/?#]+)(?:[/?#].*)?$/i.exec(address);
  if (!match || match[1].includes('@') || match[1].includes('$')) return '';
  return address;
}

function feedHost(url) {
  const match = /^https?:\/\/([^/?#]+)/i.exec(webAddress(url));
  return match ? match[1] : '';
}

// Stable namespacing for feeds that reuse simple entry GUIDs. Never persist
// an entire subscription URL in each read marker.
function sourceKey(url) {
  let x = 2166136261;
  for (let i = 0; i < url.length; i++) x = Math.imul(x ^ url.charCodeAt(i), 16777619);
  return (x >>> 0).toString(36);
}

function resetSource(ctx) {
  const s = ctx.state;
  s.feedTitle = s.topHeadline = s.sourceError = s.sourceErrorKind = '';
  s.readerTitle = s.readerSummary = s.readerUrl = s.readerMeta = '';
  s.readerKey = s.readerSource = s.readerTime = s.readerCategory = s.readerAuthor = '';
  s.sourceStatus = 'idle';
  s.sourceUpdatedAt = '--:--';
  s.feedCount = '0';
  s.undoReadKeys = [];
  s.page = 0;
  s.view = 'all';
  ctx.collections.clear('articles');
}

function syncSettings(ctx) {
  const s = ctx.state;
  const preset = text(ctx.settings?.presetFeed) || 'auto';
  const url = text(ctx.settings?.feedUrl);
  const signature = preset + '|' + url;
  const previous = text(s.syncedSettingsFeed);
  const boundary = previous.indexOf('|');
  const oldPreset = previous.slice(0, boundary);
  const oldUrl = previous.slice(boundary + 1);
  const oldKey = s.activeChannelKey;
  const defaults = isChineseHostLocale(ctx) ? ZH_SLOT_IDS : GLOBAL_SLOT_IDS;
  const selected = resolvePresetChannel(ctx.settings);
  // Keep an explicitly chosen Huxiu subscription on upgrade. Only the stock
  // Finance slot moves to the smaller China News feed.
  if (Number(s.channelRevision || 0) < 2) {
    if (oldKey === 'finance') {
      if (selected?.id === LEGACY_HUXIU.id) s.activeChannelKey = LEGACY_HUXIU.id;
      else resetSource(ctx);
    }
    s.channelRevision = 2;
  }
  if (!oldKey || oldKey === 'auto' || (previous && oldPreset !== preset) || (!previous && preset !== 'auto')) {
    s.activeChannelKey = preset === 'custom' ? 'custom' : selected?.id || defaults[0];
  }
  if (previous !== signature) {
    if (previous && (s.activeChannelKey !== oldKey || s.activeChannelKey === 'custom' && oldUrl !== url)) {
      resetSource(ctx);
    }
    s.syncedSettingsFeed = signature;
  }
}

function normalizeItem(ctx, entry, prefix, channel) {
  const title = decodeHtmlEntities(entry.title || entry.text || '');
  const url = webAddress(entry.url || entry.link);
  const publishedAt = text(entry.publishedAt || entry.pubDate);
  const key = prefix + '-' + (text(entry.id) || sourceKey(url || title));
  return {
    key, title, url, publishedAt,
    summary: cleanEditorialSummary(entry.summary || ''),
    author: decodeHtmlEntities(entry.author || ''), category: decodeHtmlEntities(entry.category || ''),
    sourceTitle: channel
  };
}

function readCurrentFeed(ctx, active, status) {
  if (active.ch.id === 'custom' && !active.feedUrl) return { rows: [], samples: false };
  const raw = ctx.collections.get('articles');
  const isPreview = flag(ctx.env?.isPreview);
  const rows = [];
  const seen = new Set();
  const sourceTitle = active.ch.id === 'custom' ? text(ctx.state.feedTitle) || feedHost(active.feedUrl) :
    resolveChannelShort(ctx, active.ch);
  const prefix = sourceKey(active.feedUrl);
  let samples = false;
  for (const row of raw) {
    if (/^sample-(?:rss-)?\d+$/.test(row.id)) {
      if (!isPreview || status.failed) continue;
      samples = true;
    }
    const item = normalizeItem(ctx, row, prefix, sourceTitle);
    if (!item.title || seen.has(item.key) || item.url && seen.has(item.url)) continue;
    seen.add(item.key);
    if (item.url) seen.add(item.url);
    rows.push(item);
  }

  if (!rows.length && isPreview && active.ch.id !== 'custom' && !status.failed && status.value === 'idle') {
    samples = true;
    for (let i = 0; i < 6; i++) {
      rows.push(normalizeItem(ctx, getSampleSpec(ctx, i), 'sample-' + active.ch.id, sourceTitle));
    }
  }
  return { rows, samples };
}

function sourceState(ctx, active) {
  const s = ctx.state;
  const value = text(s.sourceStatus).toLowerCase() || 'idle';
  const invalid = active.activeKey === 'custom' && !active.feedUrl;
  const failed = invalid || value === 'error' || value === 'auth_required';
  const kind = invalid ? 'invalid_url' : text(s.sourceErrorKind);
  const needsEdit = kind === 'invalid_feed' || kind === 'invalid_url' || kind === 'too_large';
  // Do not render host exceptions, paths or text returned by a failing server.
  const message = kind === 'invalid_url' ? ctx.t('invalidUrl')
    : kind === 'too_large' ? ctx.t('feedTooLarge')
    : kind === 'invalid_feed' ? ctx.t('invalidFeed')
    : kind === 'permission' || value === 'auth_required' ? ctx.t('permissionDenied')
    : ctx.t('syncErrorFallback');
  return { value, failed, message, needsEdit };
}

function visibleModel(ctx) {
  const s = ctx.state;
  const active = resolveActiveContext(ctx);
  const status = sourceState(ctx, active);
  const { rows, samples } = readCurrentFeed(ctx, active, status);
  const read = new Set(Array.isArray(s.readKeys) ? s.readKeys : []);
  const saved = ctx.collections.get('savedArticles');
  const bookmarks = new Set(saved.map(item => item.key));
  const scope = s.view === 'saved' ? saved : rows;
  const query = text(s.searchQuery).toLowerCase();
  const matched = scope.filter(item => {
    if (s.view === 'unread' && read.has(item.key)) return false;
    if (!query) return true;
    const fields = [item.title, item.summary, item.author, item.category, item.sourceTitle];
    return fields.some(v => text(v).toLowerCase().includes(query));
  });
  const pages = Math.max(1, Math.ceil(matched.length / PAGE_SIZE));
  const page = Math.max(0, Math.min(pages - 1, Number(s.page) || 0));
  return { active, rows, status, read, bookmarks, saved, samples, query, matched, pages, page,
    visible: matched.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE) };
}

function actions(ctx, key, model) {
  const saved = model.bookmarks.has(key);
  const read = model.read.has(key);
  return {
    saveIcon: saved ? 'star-filled' : 'star',
    saveLabel: saved ? ctx.t('unsave') : ctx.t('save'),
    readIcon: read ? 'undo' : 'check',
    readLabel: read ? ctx.t('markUnread') : ctx.t('markRead')
  };
}

function subscriptionRows(ctx, active) {
  const current = webAddress(ctx.settings?.feedUrl);
  const entries = ctx.collections.get('subscriptions').filter(entry => webAddress(entry.url));
  if (current && !entries.some(entry => entry.url === current)) {
    entries.unshift({ id: 'current', url: current, title: feedHost(current) });
  }
  return entries.map(entry => ({
    id: entry.id, url: entry.url, title: entry.title || feedHost(entry.url),
    label: feedHost(entry.url), active: String(active.activeKey === 'custom' && active.feedUrl === entry.url)
  }));
}

function project(ctx) {
  const s = ctx.state;
  const c = ctx.computed;
  const model = visibleModel(ctx);
  const { active, status, rows, read, bookmarks, visible, saved, samples, query, matched, pages, page } = model;
  const showSaved = s.view === 'saved';
  const showUnread = s.view === 'unread';
  s.activeChannelKey = active.activeKey;
  for (let i = 0; i < active.slotIds.length; i++) {
    const channel = findChannelById(active.slotIds[i]);
    c['ch' + i + 'Label'] = resolveChannelShort(ctx, channel);
    c['channel' + i + 'Title'] = resolveChannelFullTitle(ctx, channel);
  }
  c.channelChoices = ALL_CHANNELS.map(channel => ({
    id: channel.id, short: resolveChannelShort(ctx, channel), label: resolveChannelFullTitle(ctx, channel),
    active: String(active.activeKey === channel.id)
  }));
  c.hasCustomFeed = String(active.hasCustomFeed);
  c.activeChannelSlot = active.activeSlot;
  c.feedUrl = active.feedUrl;
  c.channelShortTitle = resolveChannelShort(ctx, active.ch);
  c.channelTitle = active.activeKey === 'custom'
    ? text(s.feedTitle) || feedHost(active.feedUrl) || c.channelShortTitle
    : resolveChannelFullTitle(ctx, active.ch);
  c.subscriptionRows = subscriptionRows(ctx, active);
  c.hasSubscriptions = String(c.subscriptionRows.length > 0);
  const removing = c.subscriptionRows.find(row => row.id === s.removeFeedId);
  c.removePrompt = removing ? ctx.t('confirmRemove', 'Remove {0}?', removing.title) : '';

  const updated = /^\d{2}:\d{2}$/.test(text(s.sourceUpdatedAt)) ? s.sourceUpdatedAt : '';
  const showWarning = !showSaved && status.failed;
  c.showSourceWarning = String(showWarning);
  c.errorText = status.message;
  c.recoverLabel = status.needsEdit ? ctx.t('subscriptions') : ctx.t('retry');
  c.statusText = showSaved ? '' : status.failed ? (rows.length ? [ctx.t('cached'),updated].filter(Boolean).join(' · ') : '')
    : status.value === 'loading' ? ctx.t('syncing') : samples ? ctx.t('sample')
    : updated ? `${updated} ${ctx.t('updatedSuffix')}` : '';
  c.statusColor = showWarning ? 'warning' : 'secondary';

  const unread = rows.filter(item => !read.has(item.key)).length;
  c.allLabel = ctx.t('all');
  c.unreadLabel = `${ctx.t('unread')} ${unread}`;
  c.savedLabel = `${ctx.t('saved')} ${saved.length}`;
  const undo = Array.isArray(s.undoReadKeys) && s.undoReadKeys.length > 0;
  c.bulkIcon = undo ? 'undo' : 'checklist';
  c.bulkTip = undo ? ctx.t('undoRead') : ctx.t('markAll');
  c.canMarkAll = String(undo || visible.some(item => !read.has(item.key)));
  c.hasPages = String(pages > 1);
  c.pageLabel = `${page + 1}/${pages}`;
  c.hasPrev = String(page > 0);
  c.hasNext = String(page < pages - 1);
  const lead = !showSaved && !showUnread && !query && !flag(s.searchOpen) && page === 0 ? visible[0] : null;
  const leadRead = lead && read.has(lead.key);
  const leadActions = actions(ctx, lead?.key, model);
  c.hasLead = String(Boolean(lead));
  c.leadKey = lead?.key || '';
  c.leadTitle = lead?.title || '';
  c.leadSummary = lead && lead.summary !== lead.title ? lead.summary : '';
  c.leadUrl = lead?.url || '';
  c.leadBadge = ctx.t(leadRead ? 'read' : 'leadBadge');
  c.leadTone = leadRead ? 'subtle' : 'amber';
  c.leadMeta = lead ? [lead.sourceTitle, lead.category, formatShortTime(lead.publishedAt)].filter(Boolean).join(' · ') : '';
  c.leadSaveIcon = leadActions.saveIcon;
  c.leadSaveLabel = leadActions.saveLabel;
  const offset = lead ? 1 : 0;
  c.streamRows = visible.slice(offset).map((entry, index) => {
    const rank = page * PAGE_SIZE + index + offset + 1;
    const wasRead = read.has(entry.key);
    const starred = bookmarks.has(entry.key);
    return {
      id: entry.key, key: entry.key, title: entry.title, url: webAddress(entry.url),
      rank: String(rank), isTop: String(rank <= 3),
      time: showSaved ? entry.sourceTitle : formatShortTime(entry.publishedAt),
      meta: [entry.sourceTitle, entry.publishedAt].filter(Boolean).join(' · '),
      rankLabel: starred ? '★' : wasRead ? '✓' : String(rank),
      rankColor: starred ? 'warning' : wasRead ? 'secondary' : 'accent',
      rankTip: ctx.t(starred ? 'saved' : wasRead ? 'read' : 'unread'),
      titleColor: wasRead ? 'secondary' : 'default',
      ...actions(ctx, entry.key, model)
    };
  });
  c.showStream = String(!lead || c.streamRows.length > 0);
  c.sectionTitle = showSaved ? ctx.t('saved') : showUnread ? ctx.t('unread')
    : active.activeKey === 'custom' ? c.channelTitle : ctx.t('listHeader');
  c.emptyTitleText = query ? ctx.t('searchEmptyTitle') : showSaved ? ctx.t('emptySaved')
    : status.failed ? ctx.t('emptyOffline') : status.value === 'loading' ? ctx.t('emptyTitle')
    : showUnread ? ctx.t('caughtUp') : ctx.t('emptyFeed');
  c.emptySubText = query ? ctx.t('searchEmptySubtitle') : showSaved ? ctx.t('saveHint')
    : showUnread && !status.failed ? ctx.t('all') : ctx.t('emptySubtitle');
  const reader = actions(ctx, s.readerKey, model);
  c.readerReadIcon = reader.readIcon;
  c.readerReadLabel = reader.readLabel;
  c.readerSaveIcon = reader.saveIcon;
  c.readerSaveLabel = reader.saveLabel;
  c.capsuleTitle = showSaved ? ctx.t('saved') : c.channelShortTitle || ctx.t('defaultFeedTitle');
  c.capsuleSummary = matched[0]?.title || (showWarning ? c.errorText : showSaved || showUnread || query
    ? c.emptyTitleText : ctx.t('defaultTopHeadline'));
  c.capsuleBadge = String(showSaved ? matched.length : unread);
  c.capsuleWarn = String(showWarning);
}

export function onInit(ctx) {
  syncSettings(ctx);
  project(ctx);
}

export function onSettingsChange(ctx) {
  onInit(ctx);
}

export function onSourceData(ctx) {
  const active = resolveActiveContext(ctx);
  if (active.activeKey === 'custom' && active.feedUrl && ctx.state.sourceStatus === 'ok') {
    const list = ctx.collections.get('subscriptions');
    const existing = list.find(saved => saved.url === active.feedUrl);
    const title = text(ctx.state.feedTitle) || feedHost(active.feedUrl);
    if (!existing && list.length < SUBSCRIPTION_LIMIT) {
      ctx.collections.prepend('subscriptions', { url: active.feedUrl, title });
    } else if (existing && existing.title !== title) {
      ctx.collections.update('subscriptions', existing.id, { title });
    }
  }
  project(ctx);
}

export function selectChannel(ctx) {
  const selection = text(ctx.args?.slot || ctx.args?.id || ctx.event?.value || ctx.event?.id).toLowerCase();
  const active = resolveActiveContext(ctx);
  const slot = /^slot([0-4])$/.exec(selection);
  const id = slot ? active.slotIds[Number(slot[1])] : selection;
  if (!findChannelById(id) || (id === 'custom' && !active.hasCustomFeed)) return;
  if (id !== active.activeKey) resetSource(ctx);
  ctx.state.activeChannelKey = id;
  ctx.state.view = 'all';
  clearSearch(ctx);
  // The host observes $computed.feedUrl changes and performs a single refresh,
  // including cache hydration and permission checks for the selected source.
}

export function changeView(ctx) {
  const view = ctx.args?.view;
  if (!['all','unread','saved'].includes(view)) return;
  ctx.state.view = view;
  ctx.state.page = 0;
  ctx.state.undoReadKeys = [];
  project(ctx);
}

export function turnPage(ctx) {
  const { page, pages } = visibleModel(ctx);
  const by = Number(ctx.args?.by);
  if (by !== 1 && by !== -1) return;
  ctx.state.page = Math.max(0, Math.min(page + by, pages - 1));
  ctx.state.undoReadKeys = [];
  project(ctx);
}

export function toggleSearch(ctx) {
  if (flag(ctx.state.searchOpen)) clearSearch(ctx);
  else {
    ctx.state.searchOpen = 'true';
    ctx.state.page = 0;
    ctx.state.undoReadKeys = [];
    project(ctx);
  }
}

export function onSearchChange(ctx) {
  if (typeof ctx.event?.value === 'string') ctx.state.searchQuery = ctx.event.value;
  ctx.state.page = 0;
  ctx.state.undoReadKeys = [];
  project(ctx);
}

export function clearSearch(ctx) {
  ctx.state.searchQuery = '';
  ctx.state.searchOpen = 'false';
  ctx.state.page = 0;
  ctx.state.undoReadKeys = [];
  project(ctx);
}

function findArticle(ctx, key, model) {
  if (!key) return null;
  const current = model.rows.find(article => article.key === key) || model.saved.find(article => article.key === key);
  if (current || key !== ctx.state.readerKey || !ctx.state.readerTitle) return current;
  const s = ctx.state;
  return {
    key, title: s.readerTitle, summary: s.readerSummary, url: webAddress(s.readerUrl),
    sourceTitle: s.readerSource, publishedAt: s.readerTime, author: s.readerAuthor, category: s.readerCategory
  };
}

function setRead(ctx, keys, read, undo = false) {
  const marked = new Set(Array.isArray(ctx.state.readKeys) ? ctx.state.readKeys : []);
  for (const key of keys) {
    marked.delete(key);
    if (read) marked.add(key);
  }
  ctx.state.readKeys = [...marked].slice(-READ_LIMIT);
  ctx.state.undoReadKeys = undo ? keys : [];
}

export function markRead(ctx) {
  const key = text(ctx.args?.key);
  if (!findArticle(ctx, key, visibleModel(ctx))) return;
  setRead(ctx, [key], true);
  project(ctx);
}

export function toggleRead(ctx) {
  const model = visibleModel(ctx);
  const key = text(ctx.args?.key);
  if (!findArticle(ctx, key, model)) return;
  setRead(ctx, [key], !model.read.has(key));
  project(ctx);
}

export function markVisibleRead(ctx) {
  const undo = ctx.state.undoReadKeys;
  if (Array.isArray(undo) && undo.length) {
    setRead(ctx, undo, false);
  } else {
    const model = visibleModel(ctx);
    const keys = model.visible.filter(row => !model.read.has(row.key)).map(row => row.key);
    if (!keys.length) return;
    setRead(ctx, keys, true, true);
    ctx.ui.toast(ctx.t('marked', 'Marked {0} as read', keys.length), 'info');
  }
  project(ctx);
}

export function toggleSaved(ctx) {
  const key = text(ctx.args?.key);
  if (!key) return;
  const model = visibleModel(ctx);
  const existing = model.saved.find(row => row.key === key);
  if (existing) {
    ctx.collections.remove('savedArticles', existing.id);
    ctx.ui.toast(ctx.t('removed'), 'info');
  } else {
    const row = findArticle(ctx, key, model);
    if (!row) return;
    if (model.saved.length >= SAVED_LIMIT) {
      ctx.ui.toast(ctx.t('savedFull'), 'warning');
      return;
    }
    // Keep the article excerpt locally. A feed refresh can evict the original.
    ctx.collections.prepend('savedArticles', {
      key, title: row.title, summary: row.summary, url: webAddress(row.url),
      publishedAt: row.publishedAt, author: row.author, category: row.category, sourceTitle: row.sourceTitle
    });
    ctx.ui.toast(ctx.t('saved'), 'success');
  }
  project(ctx);
}

function readArticle(ctx, article) {
  if (!article?.key) return;
  const s = ctx.state;
  s.readerKey = article.key;
  s.readerTitle = article.title;
  s.readerSummary = article.summary || '';
  s.readerUrl = webAddress(article.url);
  s.readerAuthor = article.author || '';
  s.readerCategory = article.category || '';
  s.readerTime = article.publishedAt || '';
  s.readerSource = article.sourceTitle || '';
  s.readerMeta = [s.readerCategory, s.readerAuthor, s.readerTime].filter(Boolean).join(' · ');
  setRead(ctx, [article.key], true);
  project(ctx);
}

export function openLeadReader(ctx) {
  readArticle(ctx, visibleModel(ctx).visible[0]);
}

export function openItemReader(ctx) {
  const model = visibleModel(ctx);
  const args = ctx.args || {};
  const article = args.key ? findArticle(ctx, args.key, model)
    : model.visible.find(row => row.title === args.title && row.url === webAddress(args.url));
  readArticle(ctx, article);
}

export function prepareFeed(ctx) {
  ctx.state.feedDraft = ctx.state.activeChannelKey === 'custom' ? text(ctx.settings?.feedUrl) : '';
  ctx.state.feedInvalid = false;
  ctx.state.removeFeedId = '';
  project(ctx);
}

function loadSubscription(ctx, value) {
  const url = webAddress(value);
  const s = ctx.state;
  s.feedInvalid = !url;
  if (!url) {
    project(ctx);
    return;
  }
  const subscriptions = ctx.collections.get('subscriptions');
  if (subscriptions.length >= SUBSCRIPTION_LIMIT && !subscriptions.some(row => row.url === url)) {
    ctx.ui.toast(ctx.t('feedsFull'), 'warning');
    return;
  }
  const active = resolveActiveContext(ctx);
  const changed = active.activeKey !== 'custom' || active.feedUrl !== url;
  if (changed) resetSource(ctx);
  s.activeChannelKey = 'custom';
  s.feedDraft = url;
  s.searchOpen = 'false';
  s.searchQuery = s.removeFeedId = '';
  s.view = 'all';
  s.page = 0;
  // Settings persist the active custom source. A feed joins the saved list
  // in onSourceData only after the host accepts and parses RSS or Atom.
  if (url !== text(ctx.settings?.feedUrl))
    ctx.dispatch({ type: 'settings.set', key: 'feedUrl', value: '${state.feedDraft}' });
  if (ctx.settings?.presetFeed !== 'custom')
    ctx.dispatch({ type: 'settings.set', key: 'presetFeed', value: 'custom' });
  if (url === text(ctx.settings?.feedUrl)) project(ctx);
  ctx.dispatch({ type: 'popover.close', popoverId: 'feedPopover' });
  if (!changed) ctx.dispatch({ type: 'source.refresh', targetId: 'mainFeed' });
}

export function subscribe(ctx) {
  const url = text(ctx.state.feedDraft).replace(/^feed:\/\//i, 'https://').replace(/^feed:(?=https?:\/\/)/i, '');
  loadSubscription(ctx, url);
}

export function openSubscription(ctx) {
  const row = subscriptionRows(ctx, resolveActiveContext(ctx)).find(entry => entry.id === ctx.args?.id);
  if (row) loadSubscription(ctx, row.url);
}

export function requestUnsubscribe(ctx) {
  const id = text(ctx.args?.id);
  if (!id) return;
  ctx.state.removeFeedId = id;
  project(ctx);
}

export function cancelUnsubscribe(ctx) {
  ctx.state.removeFeedId = '';
  project(ctx);
}

export function confirmUnsubscribe(ctx) {
  const s = ctx.state;
  const active = resolveActiveContext(ctx);
  const row = subscriptionRows(ctx, active).find(entry => entry.id === s.removeFeedId);
  s.removeFeedId = '';
  if (!row) return;
  if (row.id !== 'current') ctx.collections.remove('subscriptions', row.id);
  if (row.url === text(ctx.settings?.feedUrl)) {
    if (active.activeKey === 'custom') {
      resetSource(ctx);
      s.activeChannelKey = isChineseHostLocale(ctx) ? ZH_SLOT_IDS[0] : GLOBAL_SLOT_IDS[0];
    }
    s.feedDraft = '';
    if (ctx.settings?.presetFeed === 'custom') ctx.dispatch({ type: 'settings.set', key: 'presetFeed', value: 'auto' });
    ctx.dispatch({ type: 'settings.set', key: 'feedUrl', value: '' });
  } else project(ctx);
}

export function recoverSource(ctx) {
  const active = resolveActiveContext(ctx);
  if (sourceState(ctx, active).needsEdit) {
    prepareFeed(ctx);
    ctx.dispatch({ type: 'popover.open', popoverId: 'feedPopover' });
  } else ctx.dispatch({ type: 'source.refresh', targetId: 'mainFeed' });
}
