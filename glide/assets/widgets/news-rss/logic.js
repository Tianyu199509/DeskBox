// SPDX-License-Identifier: GPL-3.0-only
// © 2026 Tianyu Zhu (朱天雨). Адаптация Glide Rust, 26.12.2026.
const ALL_CHANNELS = [
  {
    "id": "news",
    "title": "Главное"
  },
  {
    "id": "finance",
    "title": "Бизнес"
  },
  {
    "id": "sspai",
    "title": "Жизнь"
  },
  {
    "id": "trend",
    "title": "Обзоры"
  },
  {
    "id": "ithome",
    "title": "Техника"
  },
  {
    "id": "hn",
    "title": "Наука"
  },
  {
    "id": "techcrunch",
    "title": "Игры"
  },
  {
    "id": "verge",
    "title": "Медиа"
  },
  {
    "id": "github",
    "title": "Код"
  }
];

function t(ctx, key, fallback) {
  if (ctx && typeof ctx.t === 'function') {
    const res = ctx.t(key, fallback || '');
    if (res) return String(res);
  }
  return fallback || '';
}

// Glide stores only channel labels in the template. URLs belong to the
// user's settings and the host approves each resolved address separately.
function findChannelById(id) {
  if (id === 'custom') return { id, title: 'Своя' };
  return ALL_CHANNELS.find(ch => ch.id === id) || ALL_CHANNELS[0];
}

function resolveChannelShort(ctx, ch) {
  return ch.title;
}

function resolveChannelFullTitle(ctx, ch) {
  return ch.title;
}

function address(ctx, id) {
  return String(ctx.settings[id === 'custom' ? 'feedUrl' : 'feed_' + id] || '').trim();
}

function initialChannel(ctx) {
  const choice = ctx.settings.presetFeed;
  if (choice && choice !== 'auto') return findChannelById(choice).id;
  if (address(ctx, 'custom')) return 'custom';
  return (ALL_CHANNELS.find(ch => address(ctx, ch.id)) || ALL_CHANNELS[0]).id;
}

function resolveActiveContext(ctx) {
  const key = ctx.state.activeChannelKey;
  const ch = findChannelById(!key || key === 'auto' ? initialChannel(ctx) : key);
  const hasCustomFeed = !!address(ctx, 'custom') || ch.id === 'custom';
  const ids = ALL_CHANNELS.map(channel => channel.id);
  const ordered = ids.filter(id => address(ctx, id)).concat(ids.filter(id => !address(ctx, id)));
  const slotIds = ordered.slice(0, 5);
  const last = hasCustomFeed ? 3 : 4;
  if (ch.id !== 'custom' && !slotIds.slice(0, last + 1).includes(ch.id)) slotIds[last] = ch.id;
  const activeSlot = ch.id === 'custom' ? 'custom' : 'slot' + slotIds.indexOf(ch.id);
  return { ch, slotIds, activeKey: ch.id, feedUrl: address(ctx, ch.id), activeSlot, hasCustomFeed };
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
  const hm = /(\d{2}:[0-9]{2})/.exec(s);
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
      url: '',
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
      url: '',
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

function loadDisplayArticles(ctx, query) {
  const raw = (ctx.collections && typeof ctx.collections.get === 'function')
    ? (ctx.collections.get('articles') || [])
    : [];

  const status = String((ctx.state && ctx.state.sourceStatus) || 'idle').trim().toLowerCase();
  const env = ctx.env || {};
  const isPreview = env.isPreview === true || env.isPreview === 'true';

  const sourceList = [];
  if (raw.length > 0) {
    for (let i = 0; i < raw.length; i++) {
      const it = raw[i] || {};
      const id = String(it.id || ('art-' + i));
      const m = /^sample-([0-5])$/.exec(id);
      if (m) {
        sourceList.push(getSampleSpec(ctx, Number(m[1])));
      } else {
        sourceList.push({
          id: id,
          title: decodeHtmlEntities(it.title || ''),
          summary: cleanEditorialSummary(it.summary || ''),
          url: String(it.url || it.link || '').trim(),
          publishedAt: formatShortTime(it.publishedAt || it.pubDate || ''),
          author: decodeHtmlEntities(it.author || ''),
          category: decodeHtmlEntities(it.category || '')
        });
      }
    }
  } else if (!query && status !== 'error' && status !== 'loading' && isPreview) {
    for (let s = 0; s < 6; s++) {
      sourceList.push(getSampleSpec(ctx, s));
    }
  }

  const out = [];
  for (let i = 0; i < sourceList.length; i++) {
    const item = sourceList[i];
    if (!item.title) continue;
    if (query) {
      const hay = (item.title + ' ' + item.summary + ' ' + item.category).toLowerCase();
      if (hay.indexOf(query) < 0) continue;
    }
    out.push(item);
  }
  return out;
}

function project(ctx) {
  const active = resolveActiveContext(ctx);
  if (ctx.state && ctx.state.activeChannelKey !== active.activeKey) {
    ctx.state.activeChannelKey = active.activeKey;
  }

  for (let s = 0; s < active.slotIds.length; s++) {
    const slotCh = findChannelById(active.slotIds[s]);
    ctx.computed['ch' + s + 'Label'] = resolveChannelShort(ctx, slotCh);
  }

  const rawFeedTitle = String((ctx.state && ctx.state.feedTitle) || '').trim();
  const chFull = resolveChannelFullTitle(ctx, active.ch);
  const chShort = resolveChannelShort(ctx, active.ch);
  const channelTitle = active.ch.id === 'custom'
    ? (rawFeedTitle || chShort || t(ctx, 'defaultFeedTitle', 'Daily Briefing'))
    : (chFull || rawFeedTitle || t(ctx, 'defaultFeedTitle', 'Daily Briefing'));

  ctx.computed.hasCustomFeed = active.hasCustomFeed ? 'true' : 'false';
  ctx.computed.activeChannelSlot = active.activeSlot;
  ctx.computed.feedUrl = active.feedUrl;
  ctx.computed.channelTitle = channelTitle;
  ctx.computed.channelShortTitle = chShort;

  const status = String((ctx.state && ctx.state.sourceStatus) || 'idle').trim();
  const updatedAt = String((ctx.state && ctx.state.sourceUpdatedAt) || '').trim();
  const suffix = t(ctx, 'updatedSuffix', '');
  if (status === 'loading') {
    ctx.computed.statusText = t(ctx, 'syncing', 'Updating…');
  } else if (status === 'error') {
    ctx.computed.statusText = t(ctx, 'syncErrorFallback', 'Sync error');
  } else if (updatedAt && updatedAt !== '--:--') {
    ctx.computed.statusText = suffix ? (updatedAt + ' ' + suffix) : updatedAt;
  } else {
    ctx.computed.statusText = ctx.env.isPreview ? 'Пример' : chShort;
  }

  const query = String((ctx.state && ctx.state.searchQuery) || '').trim().toLowerCase();
  const matched = loadDisplayArticles(ctx, query);

  const showLead = !query && matched.length > 0;
  if (showLead) {
    const lead = matched[0];
    const metaParts = [chShort];
    if (lead.publishedAt) metaParts.push(lead.publishedAt);
    ctx.computed.hasLead = 'true';
    ctx.computed.leadTitle = lead.title;
    ctx.computed.leadSummary = lead.summary;
    ctx.computed.leadUrl = lead.url;
    ctx.computed.leadMeta = metaParts.join(' · ');
  } else {
    ctx.computed.hasLead = 'false';
    ctx.computed.leadTitle = '';
    ctx.computed.leadSummary = '';
    ctx.computed.leadUrl = '';
    ctx.computed.leadMeta = '';
  }

  const startIdx = showLead ? 1 : 0;
  const maxStreamRows = query ? 7 : 5;
  const stream = [];
  for (let i = startIdx; i < matched.length && stream.length < maxStreamRows; i++) {
    const row = matched[i];
    const rank = i + 1;
    stream.push({
      id: row.id,
      rank: String(rank),
      isTop: rank <= 3 ? 'true' : 'false',
      title: row.title,
      summary: row.summary,
      url: row.url,
      time: row.publishedAt || '',
      author: row.author || chShort,
      category: row.category || chShort
    });
  }

  ctx.computed.streamRows = stream;
  ctx.computed.emptyTitleText = query
    ? t(ctx, 'searchEmptyTitle', 'No matching headlines')
    : t(ctx, 'emptyTitle', 'Syncing headlines…');
  ctx.computed.emptySubText = query
    ? t(ctx, 'searchEmptySubtitle', 'Try another keyword or clear the filter')
    : t(ctx, 'emptySubtitle', 'Switch channels above or click Refresh');

  const topTitle = matched.length > 0 ? matched[0].title : t(ctx, 'defaultTopHeadline', 'Click refresh for headlines');
  ctx.computed.capsuleTitle = chShort || t(ctx, 'defaultFeedTitle', 'Daily Briefing');
  ctx.computed.capsuleSummary = topTitle;
  ctx.computed.capsuleBadge = String(matched.length);
}

export function onInit(ctx) {
  project(ctx);
}

export function onSettingsChange(ctx) {
  ctx.state.activeChannelKey = initialChannel(ctx);
  ctx.state.feedTitle = '';
  project(ctx);
}

export function onSourceData(ctx) {
  project(ctx);
}

export function selectChannel(ctx) {
  const selected = String(ctx.args.slot || ctx.args.id || ctx.event.value || '');
  const match = /^slot([0-4])$/.exec(selected);
  const active = resolveActiveContext(ctx);
  const id = match ? active.slotIds[Number(match[1])] : selected;
  if (!id || (id !== 'custom' && !active.slotIds.includes(id))) return;
  ctx.state.activeChannelKey = id;
  ctx.state.feedTitle = '';
  project(ctx);
  // A changed URL always needs a fresh user grant in the host.
  if (id === active.activeKey && active.feedUrl) {
    ctx.dispatch({ type: 'source.refresh', targetId: 'mainFeed' });
  }
}

export function toggleSearch(ctx) {
  const open = String((ctx.state && ctx.state.searchOpen) || 'false') === 'true';
  ctx.state.searchOpen = open ? 'false' : 'true';
  if (open) ctx.state.searchQuery = '';
  project(ctx);
}

export function onSearchChange(ctx) {
  if (ctx.event && typeof ctx.event.value === 'string') {
    ctx.state.searchQuery = ctx.event.value;
  }
  project(ctx);
}

export function clearSearch(ctx) {
  ctx.state.searchQuery = '';
  ctx.state.searchOpen = 'false';
  project(ctx);
}

export function openLeadReader(ctx) {
  const active = resolveActiveContext(ctx);
  const chShort = resolveChannelShort(ctx, active.ch);
  const matched = loadDisplayArticles(ctx, '');
  if (!matched.length) return;
  const lead = matched[0];
  ctx.state.readerTitle = lead.title;
  ctx.state.readerSummary = lead.summary;
  ctx.state.readerUrl = lead.url;
  ctx.state.readerMeta = chShort + (lead.publishedAt ? ' · ' + lead.publishedAt : '');
  project(ctx);
}

export function openItemReader(ctx) {
  const args = ctx.args || {};
  ctx.state.readerTitle = String(args.title || '');
  ctx.state.readerSummary = String(args.summary || '');
  ctx.state.readerUrl = String(args.url || '');
  ctx.state.readerMeta = String(args.category || '') + (args.time ? ' · ' + args.time : '');
  project(ctx);
}
