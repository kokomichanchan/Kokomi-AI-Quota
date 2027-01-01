import { h, tokens, usd, money, duration, clock, ago, paceOf, severityOf, badgeOf, outlookOf, mainOf, staleOf, tip, toast, api, rate, spark, SOURCES } from './ui.js';
import { logoOf, titleOf, scaleHint, boostText, comingText, countOf, countNow, saidText, balanceLevel, spendCells, rateText, amountText } from './format.js';
import { renderStats } from './stats.js';
import { renderHelp, foundPanel, launchText } from './help.js';

const view = document.getElementById('view');
const TABS = ['quota', 'stats', 'accounts', 'settings', 'help'];
let tab = TABS.includes(location.hash.slice(1)) ? location.hash.slice(1) : 'quota';
let state = null;
let summary = null;
let details = {}; // 每张卡片的本机消耗和额度走势
let lastPaint = '';
let epoch = 0; // 要求整页重画时加一
let found = null; // 在这台电脑上找到的 agent、订阅和 API;要显示清单时才去找
let billsSeen = null;
let navSeen = null; // 托盘里点“设置”时,已经开着的页面要切过去
let dragging = null; // 正在拖的账号;拖着的时候不重画,免得卡片从手底下换掉

// 各家的代表色,统计页(ui.js 的 SOURCES)和悬浮窗(widget.js 的 COLORS)用同一套
// 卡片用的颜色:--c 是走势和柱子(默认各家标准色),--bar 是额度条(默认蓝);设置里单独选了颜色就都用那个
const tint = (p, look = p) => { const own = state.settings.barColors[p]; return own ? `--c:${own};--bar:${own}` : `--c:${DOTS[look] || 'var(--s4)'}`; };
const DOTS = { claude: 'var(--s2)', codex: 'var(--s6)', antigravity: 'var(--s7)', gemini: 'var(--s7)', deepseek: 'var(--s1)', novelai: 'var(--s9)' };
const INITIALS = { claude: 'C', codex: 'Cx', antigravity: 'Ag', gemini: 'Gm', deepseek: 'Ds', novelai: 'Na' };

// 各家自己的 logo;没有图的平台用字母
function avatar(provider, name, extra = '') {
  const logo = logoOf(provider);
  const inside = !logo ? (INITIALS[provider] || name.slice(0, 1))
    : logo.mono ? h('i', { class: 'mono', style: `--m:url(/logos/${logo.file})` })
      : h('img', { src: `logos/${logo.file}`, alt: '', draggable: 'false' });
  return h('span', { class: `avatar ${extra}`, 'aria-hidden': 'true' }, inside);
}

const act = (fn) => async (...args) => {
  try { await fn(...args); } catch (e) { toast('出错了:' + e.message); }
};

const login = act(async (id) => {
  await api(`/api/accounts/${id}/login`, { method: 'POST' });
  toast('已打开登录窗口,按窗口里的提示完成登录,之后会自动刷新');
});

const refresh = act(async (id) => {
  await api('/api/refresh', { method: 'POST', body: id ? { id } : {} });
  await load();
});

// ---------- 额度页 ----------
const saveSettings = act(async (body) => { await api('/api/settings', { method: 'POST', body }); await load(true); });

const resetMode = () => localStorage.getItem('aiq.reset') || 'left';
const toggleReset = () => { localStorage.setItem('aiq.reset', resetMode() === 'left' ? 'at' : 'left'); paint(true); };
/** 拖动滑块、取色、打字的过程中就先发过去,悬浮窗跟着变;本页等松手后再整个更新 */
let liveNext = null;
let liveBusy = false;
async function live(body) {
  liveNext = body;
  if (liveBusy) return;
  liveBusy = true;
  while (liveNext) {
    const now = liveNext;
    liveNext = null;
    try { await api('/api/settings', { method: 'POST', body: now }); } catch {}
    await new Promise((done) => setTimeout(done, 60));
  }
  liveBusy = false;
}

const toggleDisplay = () => saveSettings({ display: state.settings.display === 'remaining' ? 'used' : 'remaining' });

const percentText = (w, remaining) => `${Math.round(remaining ? 100 - w.usedPercent : w.usedPercent)}`;

function meter(w, remaining) {
  const shown = remaining ? 100 - w.usedPercent : w.usedPercent;
  const pace = paceOf(w);
  const mark = pace ? (remaining ? 100 - pace.elapsed : pace.elapsed) : null;
  const el = h('div', { class: 'meter', role: 'meter', 'aria-label': w.label, 'aria-valuemin': 0, 'aria-valuemax': 100, 'aria-valuenow': Math.round(shown), tabindex: 0 },
    h('i', { style: `width:${shown}%` }),
    mark !== null && h('b', { class: 'pace', style: `left:${mark}%` }));
  return tip(el, () => [`剩 ${percentText(w, true)}% · 已用 ${percentText(w, false)}%`,
    pace && `本周期时间还剩 ${Math.round(100 - pace.elapsed)}%`,
    pace && (remaining ? '竖线:匀速使用的话,现在应该剩到这里' : '竖线:匀速使用的话,现在应该用到这里')].filter(Boolean).join('\n'));
}

function windowRow(w, stale) {
  const remaining = state.settings.display === 'remaining';
  const now = Date.now();
  const expired = w.resetsAt && w.resetsAt <= now;
  const badge = badgeOf(w, state.settings.notifyAt, now);
  const outlook = !stale && outlookOf(w, remaining, now); // 旧数据推不出靠谱的预测
  const when = (ts, word) => (resetMode() === 'left' ? `${duration(ts - now)}后${word}` : `${clock(ts, now)} ${word}`);
  const reset = w.fullAt > now ? when(w.fullAt, '回满') : !w.resetsAt ? '' : expired ? '已到重置时间,等待刷新'
    : when(w.resetsAt, '重置');
  return h('div', { class: `win sev-${severityOf(w, state.settings.notifyAt)}`, 'data-win': w.id },
    h('div', { class: 'win-top' },
      h('span', {}, w.label, badge && h('span', { class: `pill ${badge.tone}` }, badge.text)),
      h('button', { class: 'value', title: '点击切换 剩余 / 已用', onclick: toggleDisplay },
        h('small', {}, remaining ? '剩' : '已用'), ' ', h('span', { 'data-num': w.id }, percentText(w, remaining)), h('small', {}, '%'))),
    meter(w, remaining),
    h('div', { class: 'win-foot' },
      reset && h('button', { class: 'link', title: '点击切换 倒计时 / 具体时间', onclick: toggleReset }, reset),
      w.detail && h('span', { class: 'outlook' }, w.detail),
      w.perDay > 0 && tip(h('span', { class: 'rate' }, rateText(w)), () => `约 ${duration(86400e3 / w.perDay)}恢复 1%\n从 0 到满约 ${Math.round(1000 / w.perDay) / 10} 天`),
      outlook && h('span', { class: `outlook ${outlook.tone}` }, outlook.text)));
}

function errorNotice(a) {
  const e = a.error;
  const needLogin = e.code === 'signed_out' && a.canLogin;
  const stale = a.fetchedAt ? `,下面是 ${ago(a.fetchedAt)}的数据` : '';
  return h('div', { class: `notice ${needLogin || ['bad_key', 'verify'].includes(e.code) ? 'bad' : ''}` },
    h('span', {}, `${e.message}${stale}`),
    e.link && h('a', { class: 'btn small primary', href: e.link, target: '_blank', rel: 'noopener noreferrer' }, '去验证'),
    needLogin ? h('button', { class: 'btn small primary', onclick: () => login(a.id) }, '登录')
      : h('button', { class: 'btn small', onclick: () => refresh(a.id) }, '重试'));
}

const tierChips = (a) => [
  a.plan && h('span', { class: 'chip plan' }, a.plan),
  a.plan && a.scale && h('span', { class: 'chip scale', title: scaleHint(a.scale) }, a.scale),
  a.boost && h('span', { class: 'chip boost', title: `官方限时活动,到 ${clock(a.boost.to)} 结束。用掉的只算 1/${a.boost.times},上面的百分比已经是这样算的` }, boostText(a.boost)),
];

/** 倒计时每秒只换这几个字,不重画卡片 */
function tick(box) {
  const { name, lead, time } = countNow(JSON.parse(box.dataset.count));
  [name, lead, time].forEach((text, i) => { const el = box.children[i]; if (el.textContent !== text) el.textContent = text; });
}
setInterval(() => document.querySelectorAll('[data-count]').forEach(tick), 500);

/** 预告的下一次重置:框起来,带倒计时 */
function comingPart(next, said) {
  const count = countOf(next);
  const head = h('div', { class: 'count' }, h('span', { class: 'chip boost' }, '预告重置'), h('span', { class: 'lead' }), h('b', {}));
  if (count) { head.dataset.count = JSON.stringify(count); tick(head); }
  return h('div', { class: 'coming' }, head,
    h('div', {}, comingText(next), !next.due && next.from && h('span', { class: 'muted' }, ' 网站推测')),
    said);
}

/** Codex 的临时重置:上一次什么时候、这个号收到没有,下一次说了没有。收不到的号不框预告 */
function resetsPart({ last, next, never }) {
  const said = (r) => r.text && h('div', { class: 'said muted' }, `Tibo ${clock(r.at)} 说${saidText(r)} `, r.url && h('a', { href: r.url, target: '_blank', rel: 'noopener noreferrer' }, '原帖'));
  const line = (name, time, more) => h('div', { class: 'line' }, h('span', {}, name), h('b', {}, time), more);
  const title = 'Tibo 是 OpenAI 管 Codex 的人。时间由 tibosay.com 从他在 X 上的发言整理,不是官方接口';
  return h('div', { title }, next && !never && comingPart(next, said(next)), h('div', { class: 'resets' },
    next && never && [line('预告重置', comingText(next), !next.due && next.from && h('span', { class: 'muted' }, '网站推测')), said(next)],
    line(last.banked ? '上次送重置券' : '上次临时重置', clock(last.at),
      h('span', { class: last.got ? 'good' : 'muted', title: last.got === null ? '' : '看你自己的每周额度是不是在那时候重新起算的' }, last.got ? '这个号收到了' : last.got === false ? '这个号没收到' : ago(last.at))),
    !next && said(last),
    never && h('div', { class: 'muted' }, '最近几次这个号都没收到,多半不在重置范围里')));
}

/** 这台电脑上有没有会话在干活;看不出来的平台和没在跑的都不标 */
const runChips = ({ activity: r }) => r && [
  r.busy > 0 && h('span', { class: 'chip run', title: `这台电脑上有 ${r.busy} 个会话正在干活` }, '运行中', r.busy > 1 && ` ${r.busy}`),
  r.waiting > 0 && h('span', { class: 'chip run waiting', title: `有 ${r.waiting} 个会话停下来等你回话` }, '等你回话', r.waiting > 1 && ` ${r.waiting}`),
];

/**
 * 拖着换顺序(额度页的卡片、账号页的每一行):它跟着鼠标走,别的实时让位,松手才保存。
 * 鼠标落在哪一格就换到哪一格;换完以后同一格要先离开再进来才会再换,免得高矮不同的两张卡来回跳
 */
function lift(down, id) {
  if (down.button !== 0 || down.pointerType === 'touch' || dragging || down.target.closest('button, a, input, select, label')) return;
  const box = down.currentTarget.closest('[data-id]');
  const list = box.parentElement;
  const cards = () => [...list.children];
  const original = cards();
  const calm = matchMedia('(prefers-reduced-motion: reduce)').matches;
  let ghost = null;
  let slots = []; // 每张卡片现在的格子,按整页算,滚动后还能用
  let blocked = null;
  let at = down;
  let frame = 0;
  const measure = () => { slots = cards().map((el) => { const q = el.getBoundingClientRect(); return { el, x: q.left + scrollX, y: q.top + scrollY, w: q.width, h: q.height }; }); };
  const settle = () => cards().forEach((el) => el.getAnimations().forEach((m) => m.cancel()));
  const reorder = (change) => {
    const was = new Map(cards().map((el) => [el, el.getBoundingClientRect()]));
    settle();
    change();
    measure();
    if (calm) return;
    for (const { el, x, y } of slots) {
      const [dx, dy] = [was.get(el).left + scrollX - x, was.get(el).top + scrollY - y];
      if (dx || dy) el.animate([{ transform: `translate(${dx}px,${dy}px)` }, { transform: 'none' }], { duration: 180, easing: 'ease-out' });
    }
  };
  const start = () => {
    const q = box.getBoundingClientRect();
    ghost = box.cloneNode(true);
    ghost.classList.add('ghost');
    Object.assign(ghost.style, { left: `${q.left}px`, top: `${q.top}px`, width: `${q.width}px`, height: `${q.height}px` });
    document.body.append(ghost);
    document.body.classList.add('moving');
    getSelection().removeAllRanges();
    document.getElementById('tip').hidden = true;
    box.classList.add('dragging');
    dragging = id;
    measure();
    frame = requestAnimationFrame(scroll);
  };
  const place = () => {
    ghost.style.transform = `translate(${at.clientX - down.clientX}px,${at.clientY - down.clientY}px)`;
    const [x, y] = [at.clientX + scrollX, at.clientY + scrollY];
    const over = slots.find((c) => x >= c.x && x < c.x + c.w && y >= c.y && y < c.y + c.h)?.el;
    if (over !== blocked) blocked = null;
    if (!over || over === box || over === blocked) return;
    blocked = over;
    const all = cards();
    reorder(() => (all.indexOf(box) < all.indexOf(over) ? over.after(box) : over.before(box)));
  };
  // 拖到窗口上下边缘时自动滚动
  const scroll = () => {
    const near = at.clientY < 90 ? at.clientY - 90 : at.clientY > innerHeight - 60 ? at.clientY - innerHeight + 60 : 0;
    const before = scrollY;
    if (near) scrollBy(0, near / 5);
    if (scrollY !== before) place();
    frame = requestAnimationFrame(scroll);
  };
  const move = (e) => {
    at = e;
    if (!e.buttons) return end(true); // 在窗口外面松的手
    if (!ghost && Math.hypot(e.clientX - down.clientX, e.clientY - down.clientY) < 6) return;
    if (!ghost) start();
    place();
  };
  const end = async (keep) => {
    for (const [type, fn] of Object.entries(events)) window.removeEventListener(type, fn, type === 'keydown');
    if (!ghost) return;
    cancelAnimationFrame(frame);
    if (!keep) reorder(() => list.append(...original));
    const spot = slots.find((c) => c.el === box);
    const from = ghost.getBoundingClientRect();
    if (!calm && spot && box.isConnected) await Promise.race([new Promise((go) => setTimeout(go, 220)), ghost.animate([{ transform: ghost.style.transform }, { transform: `translate(${spot.x - scrollX - from.left + at.clientX - down.clientX}px,${spot.y - scrollY - from.top + at.clientY - down.clientY}px)` }], { duration: 140, easing: 'ease-out' }).finished.catch(() => {})]); // 窗口被挡住时动画不走,最多等一下
    ghost.remove();
    document.body.classList.remove('moving');
    box.classList.remove('dragging');
    const target = keep && original[cards().indexOf(box)];
    dragging = null;
    lastPaint = '';
    if (target && target !== box) moveAccount(id, target.dataset.id);
    else paint();
  };
  const events = {
    pointermove: move, pointerup: () => end(true), pointercancel: () => end(false), blur: () => end(false),
    keydown: (e) => { if (e.key === 'Escape' && ghost) { e.preventDefault(); e.stopPropagation(); end(false); } },
  };
  for (const [type, fn] of Object.entries(events)) window.addEventListener(type, fn, type === 'keydown');
}

function card(a) {
  const stale = staleOf(a);
  // 刚限流、数据还新的时候不用大块提示打扰,底部一行就够
  const quiet = a.error && a.error.code === 'rate_limited' && a.fetchedAt && !stale;
  const grab = { 'data-grab': '', title: '按住拖动,换顺序', onpointerdown: (e) => lift(e, a.id) };
  const title = titleOf(a.label, a.plan, a.scale);
  const more = details[a.id];
  return h('article', { class: `card ${stale ? 'stale' : ''}`, id: `card-${a.id}`, 'data-id': a.id, style: tint(a.provider, a.logo) },
    h('div', { class: 'card-head', ...grab },
      avatar(a.logo || a.provider, a.providerName),
      h('div', { class: 'grow' },
        h('div', { class: 'card-name' }, h('span', { class: 'card-title', title: a.label }, title), ...tierChips(a), runChips(a)),
        h('div', { class: 'card-sub muted' },
          h('span', { class: 'ellipsis', title: a.email || '' }, [a.providerName !== title && a.providerName, a.email].filter(Boolean).join(' · ') || a.providerName),
          a.fetchedAt && h('span', { class: stale ? 'warn-text' : '', title: `${stale ? '这是旧数据,' : ''}${ago(a.fetchedAt)}更新` }, `${stale ? '旧数据 · ' : ''}${ago(a.fetchedAt)}`))),
      h('button', { class: `icon-btn ${a.loading ? 'spin' : ''}`, title: '刷新', 'aria-label': `刷新 ${a.label}`, disabled: a.loading, onclick: () => refresh(a.id) }, '⟳')),
    a.error && !quiet && errorNotice(a),
    a.duplicateOf && h('div', { class: 'notice' },
      h('span', {}, `和「${a.duplicateOf}」是同一个账号,额度是共用的`),
      a.canLogin && h('button', { class: 'btn small', onclick: () => login(a.id) }, '换账号登录')),
    !a.error && !a.fetchedAt && h('div', { class: 'muted' }, a.loading ? '正在查询…' : '等待查询'),
    a.windows.map((w) => windowRow(w, stale)),
    a.resets && resetsPart(a.resets),
    a.balances.map((b) => balanceRow(b, b === a.balances.find((x) => x.track) ? more?.spent : null, a.billPage)),
    more?.trend.length > 0 && trendPart(a, more.trend),
    a.billPage && a.balances.some((b) => b.spend) && billPart(a, more?.bill, more?.billNote),
    (a.notes.length > 0 || quiet || a.boost) && h('div', { class: 'notes push muted' },
      a.boost && h('div', {}, `${boostText(a.boost)}额度到 ${clock(a.boost.to)}(还有 ${duration(a.boost.to - Date.now())}):用掉的只算 1/${a.boost.times}`),
      a.notes.map((n) => h('div', {}, n)),
      quiet && h('div', { title: a.error.message }, `之后一次没查成(限流),${a.nextAt > Date.now() ? `${duration(a.nextAt - Date.now())}后` : '马上'}重试`)));
}

function balanceRow(b, daily, billPage) {
  const level = balanceLevel(b);
  const c = b.spend && spendCells(b);
  const cell = (label, value) => h('div', {}, h('span', { class: 'muted' }, label), h('b', {}, value));
  const hints = c ? [
    !billPage && [c.today, c.week, c.month].includes('—') && `余额从 ${clock(b.spend.since)} 开始记录,「—」的那几项记满后出数字`,
    b.spend.total == null && '总消费:在「账号」里点编辑,填上官网页面的累计消费,之后自动往上加',
  ].filter(Boolean) : [];
  const max = Math.max(0, ...(daily || []).map((d) => d.spent || 0));
  return h('div', { class: 'purse' },
    h('div', { class: 'money' }, h('span', {}, b.label), h('b', { class: level === 'ok' ? '' : `${level}-text` }, amountText(b), b.id === 'anlas' && h('i', { class: 'anlas', title: 'Anlas' }))),
    c && h('div', { class: 'spend four' }, cell('今天花费', c.today), cell('近 7 天', c.week), cell('近 30 天', c.month), cell('总消费', c.total)),
    max > 0 && bars(daily, (d) => d.spent || 0, `近 30 天每天的花费,最多一天 ${money(max, b.currency)}`,
      (d) => `${d.day}\n${d.spent === null ? '还没开始记录' : `花费 ${money(d.spent, b.currency)}`}`),
    b.toppedUp != null && h('div', { class: 'muted from' }, `充值余额 ${money(b.toppedUp, b.currency)} · 赠送余额 ${money(b.granted || 0, b.currency)}`),
    (b.detail || b.due) && h('div', { class: 'muted' }, [b.detail, b.due].filter(Boolean).join(' · ')),
    hints.map((t) => h('div', { class: 'muted' }, t)));
}

/** 近 30 天每天一根柱子,鼠标指着看当天的数 */
function bars(days, valueOf, label, hint) {
  const max = Math.max(...days.map(valueOf));
  return h('div', { class: 'days', role: 'img', 'aria-label': label },
    days.map((d) => tip(h('span', {}, valueOf(d) > 0 && h('i', { style: `height:${Math.max(4, (valueOf(d) / max) * 100)}%` })), hint(d))));
}
const dayBars = (daily) => bars(daily, (d) => d.total, `近 30 天每天的 token,最多一天 ${tokens(Math.max(...daily.map((d) => d.total)))}`,
  (d) => (d.total > 0 ? `${d.day}\n${tokens(d.total)} token · 折算 ${usd(d.cost)}\n${d.requests.toLocaleString()} 次请求` : `${d.day}\n没有记录`));

const billNotes = new Map(); // 账号 → 这次导入的结果。写在卡片上:提示条几秒就没了,容易错过
/** 导入官网账单(选的或者拖进来的) */
async function importBills(a, files) {
  const say = (text, bad = false) => { billNotes.set(a.id, { text, bad }); paint(true); };
  const zips = [...files].filter((f) => /\.zip$/i.test(f.name));
  if (!zips.length) return files.length && say('要选官网下载的那个 ZIP,不用解压', true);
  say('正在导入…');
  try {
    const spans = [];
    for (const file of zips) {
      const data = await new Promise((resolve, reject) => { const r = new FileReader(); r.onload = () => resolve(r.result.split(',')[1]); r.onerror = () => reject(new Error('文件读不出来')); r.readAsDataURL(file); });
      spans.push(...(await api(`/api/accounts/${a.id}/bill`, { method: 'POST', body: { data, at: file.lastModified } })).spans);
    }
    billNotes.set(a.id, { text: `已导入 ${spans.map((s) => `${dayText(s.from)} – ${dayText(s.to)}`).join('、')}` });
    await Promise.all([loadSummary(), load()]);
    paint(true);
  } catch (e) { say(`没导进去:${e.message}`, true); }
}
const dayText = (day) => `${Number(day.slice(5, 7))}/${Number(day.slice(8))}`;

// 把 ZIP 拖到页面上:落在哪张卡片就导给谁;只有一个能导账单的账号时,落在哪里都行。别的文件也接住,免得浏览器跳走
const carriesFiles = (e) => [...(e.dataTransfer?.types || [])].includes('Files');
function billTarget(e) {
  if (!state || tab !== 'quota') return null;
  const able = state.accounts.filter((a) => a.enabled && a.billPage);
  return able.length === 1 ? able[0] : able.find((a) => a.id === e.target.closest?.('.card')?.dataset.id) || null;
}
const markDrop = (a) => { for (const el of document.querySelectorAll('.card')) el.classList.toggle('dropping', el.dataset.id === a?.id); };
document.addEventListener('dragover', (e) => {
  if (!carriesFiles(e)) return;
  e.preventDefault();
  const a = billTarget(e);
  e.dataTransfer.dropEffect = a ? 'copy' : 'none';
  markDrop(a);
});
document.addEventListener('dragleave', (e) => { if (!e.relatedTarget) markDrop(null); });
document.addEventListener('drop', (e) => {
  if (!carriesFiles(e)) return;
  e.preventDefault();
  markDrop(null);
  const a = billTarget(e);
  if (a) importBills(a, e.dataTransfer.files);
});

/** DeepSeek 的接口只给余额;官网导出的账单里有每天的花费、token 和请求次数,导进来就齐了 */
function billPart(a, bill, missed) {
  const picker = h('input', { type: 'file', accept: '.zip', multiple: true, hidden: true, 'aria-label': '选择账单 ZIP', onchange: (e) => importBills(a, e.target.files) });
  const pick = h('button', { class: 'btn small', onclick: () => picker.click() }, bill ? '导入新账单' : '导入账单');
  const said = billNotes.get(a.id) || (missed ? { text: missed, bad: true } : null);
  const result = said && h('div', { class: said.bad ? 'notice bad' : 'muted', role: 'status' }, said.text);
  const page = h('a', { class: 'btn small', href: a.billPage, target: '_blank', rel: 'noopener noreferrer' }, '打开官网用量页');
  const gaps = a.balances.some((b) => b.spend && Object.values(spendCells(b)).slice(0, 3).includes('—'));
  if (!bill) return h('section', { class: 'fill' }, h('div', { class: 'todo' },
    h('b', {}, '导入官网账单,看每天的花费'),
    h('div', { class: 'muted' }, '接口只给余额。在官网用量页点「导出」,下载好会自动导进来;没反应就把 ZIP 拖到这里。'),
    h('div', { class: 'picks' }, page, pick, picker), result));
  const cell = (label, value) => h('div', {}, h('span', { class: 'muted' }, label), h('b', {}, value));
  return h('section', { class: 'part' },
    h('div', { class: 'part-title' }, `官网账单 · ${dayText(bill.from)} – ${dayText(bill.to)}`, h('span', { class: 'muted' }, `算到 ${clock(bill.until)}`)),
    h('div', { class: 'spend' }, cell('花费', money(bill.cost, bill.currency)), cell('token', tokens(bill.tokens)), cell('请求', `${bill.requests.toLocaleString()} 次`)),
    h('dl', { class: 'facts' },
      bill.hit != null && [h('dt', {}, '缓存命中'), h('dd', {}, `${bill.hit.toFixed(1)}%`)],
      bill.tokens > 0 && [h('dt', {}, '每百万 token'), h('dd', {}, money((bill.cost / bill.tokens) * 1e6, bill.currency))],
      bill.requests > 0 && [h('dt', {}, '每千次请求'), h('dd', {}, money((bill.cost / bill.requests) * 1000, bill.currency))],
      bill.models.length > 0 && [h('dt', {}, '按模型'), h('dd', {}, bill.models.map((m) => h('div', { class: 'fact' }, h('span', { class: 'ellipsis', title: m.model }, m.model === 'tool-search' ? '联网搜索' : m.model), h('b', {}, money(m.cost, bill.currency)))))]),
    gaps && h('div', { class: 'muted' }, '还有几天没有记录:在官网导出时把日期选成近 30 天,再导一次就齐了。'),
    h('div', { class: 'picks' }, page, pick, picker), result);
}

/** 一个模型平时多快、慢的时候多慢、今天怎么样,后面跟着近 7 天的走势 */
function speedRow(s) {
  const slower = s.today != null && s.today < s.rate * 0.7;
  return h('div', { class: 'speed', title: `${s.model},近 7 天 ${s.samples.toLocaleString()} 次请求。平时 = 中位数,慢时 = 最慢的那一成。按整次请求算,包括排队、思考和等第一个字的时间` },
    h('span', { class: 'ellipsis' }, s.model), spark(s.daily), h('b', {}, `${rate(s.rate)} token/秒`),
    h('small', { class: 'muted' }, [
      s.slow != null && `慢时 ${rate(s.slow)}`,
      s.today != null && h('span', { class: slower ? 'warn-text' : '' }, `今天 ${rate(s.today)}${slower ? ',比平时慢' : ''}`),
      s.ttft && `首字 ${(s.ttft / 1000).toFixed(1)} 秒`,
    ].filter(Boolean).flatMap((x, i) => (i ? [' · ', x] : [x]))));
}

/** 一家工具在这台电脑上用了多少。日志不分账号,所以一家一张,不放进账号卡片里重复 */
function useCard(a, u, owners) {
  const cell = (label, v) => h('div', {}, h('span', { class: 'muted' }, label), h('b', {}, tokens(v.total)), h('span', { class: 'muted' }, `折算 ${usd(v.cost)}`));
  const whose = owners.length > 1 ? `${owners.map((o) => o.label).join('、')} 合计` : owners[0].label !== a.providerName ? owners[0].label : owners[0].email || '本机记录';
  return h('section', { class: 'panel use', style: tint(a.provider) },
    h('div', { class: 'card-head', style: 'cursor:default' }, avatar(a.provider, a.providerName),
      h('div', { class: 'grow' },
        h('div', { class: 'card-title' }, a.providerName),
        h('div', { class: 'muted ellipsis', title: owners.length > 1 ? '本机日志没写每次请求是哪个账号发的,分不开' : '' },
          whose))),
    h('div', { class: 'spend' }, cell('今天', u.today), cell('近 7 天', u.week), cell('近 30 天', u.month)),
    dayBars(u.daily),
    h('div', { class: 'span-ends muted' }, h('span', {}, u.daily[0]?.day.slice(5).replace('-', '/')),
      h('span', { class: 'ellipsis' }, [`${u.month.requests.toLocaleString()} 次请求`, u.hit != null && `缓存命中 ${u.hit.toFixed(1)}%`].filter(Boolean).join(' · ')), h('span', {}, '今天')),
    h('div', { class: 'halves' },
      h('div', {}, h('h3', {}, '常用模型'), u.models.map((m) => h('div', { class: 'model' },
        h('span', { class: 'ellipsis', title: m.model }, m.model), h('b', {}, m.share < 1 ? '<1%' : `${Math.round(m.share)}%`),
        h('div', { class: 'mini-bar' }, h('i', { style: `width:${m.share}%` }))))),
      u.speeds.length > 0 && h('div', {}, h('h3', {}, '响应速度', h('span', { class: 'muted' }, ' · 近 7 天')), u.speeds.map(speedRow))));
}

function usesPart(accounts) {
  const first = accounts.filter((a, i) => details[a.id]?.usage && accounts.findIndex((b) => b.provider === a.provider) === i);
  return first.length > 0 && [
    h('h2', { class: 'group-title' }, '本机消耗', h('span', { class: 'muted' }, '各工具在这台电脑上的记录,网页版和手机上的不算')),
    h('div', { class: 'uses' }, first.map((a) => useCard(a, details[a.id].usage, accounts.filter((b) => b.provider === a.provider)))),
  ];
}

/** 额度走势:每项额度一条线,上沿是 100%,下沿是 0%。几小时就重置的看近 24 小时,按周算的看近 7 天 */
function trendPart(a, trend) {
  const remaining = state.settings.display === 'remaining';
  const now = Date.now();
  const rows = trend.map(({ id, points }) => {
    const w = a.windows.find((x) => x.id === id);
    if (!w) return null;
    const start = now - (w.periodMs && w.periodMs < 86400e3 ? 1 : 7) * 86400e3;
    // 起点之前的最后一个读数挪到起点上,线才从最左边开始
    const before = points.findLast(([ts]) => ts < start);
    const seen = [...before ? [[start, before[1]]] : [], ...points.filter(([ts]) => ts >= start)];
    const from = seen[0]?.[0];
    const hours = Math.round((now - from) / 3600e3);
    if (!(hours >= 1)) return null;
    const x = (ts) => (((ts - from) / (now - from)) * 200).toFixed(1);
    const y = (used) => (2 + (1 - (remaining ? 100 - used : used) / 100) * 24).toFixed(1);
    const path = seen.map(([ts, used], i) => (i ? `H${x(ts)}V${y(used)}` : `M0,${y(used)}`)).join('') + 'H200';
    const svg = h('svg', { viewBox: '0 0 200 28', preserveAspectRatio: 'none', role: 'img', 'aria-label': `${w.label}的走势` },
      h('path', { class: 'area', d: `${path}V28H0Z` }), h('path', { class: 'line', d: path }));
    let at = now;
    svg.addEventListener('pointermove', (e) => { const r = svg.getBoundingClientRect(); at = from + ((e.clientX - r.left) / r.width) * (now - from); });
    const read = () => { const used = (seen.findLast(([ts]) => ts <= at) || seen[0])[1]; return `${clock(at, now)}\n${remaining ? '剩' : '已用'} ${Math.round(remaining ? 100 - used : used)}%`; };
    return { label: w.label, span: `近 ${hours < 48 ? `${hours} 小时` : `${Math.round(hours / 24)} 天`}`, plot: h('div', { class: 'trend-plot' }, tip(svg, read)) };
  }).filter(Boolean);
  const same = rows.every((r) => r.span === rows[0].span); // 都一样长就只在标题上写一次
  return rows.length > 0 && h('section', { class: 'part trend-part' },
    h('div', { class: 'part-title' }, '额度走势', same && h('span', { class: 'muted' }, rows[0].span)),
    h('div', { class: rows.length === 1 ? 'trend one' : 'trend', style: `--n:${rows.length}` }, rows.map((r) => [h('div', { class: 'trend-name' }, h('div', { class: 'ellipsis', title: r.label }, r.label), !same && h('small', {}, r.span)), r.plot])));
}

const moveAccount = act(async (id, target) => {
  await api(`/api/accounts/${id}`, { method: 'PATCH', body: { moveTo: target } });
  await load(true);
});

/** 一行放几张卡:放得下的几种列数里,挑最后一行空位最少的,一样就挑列数多的 */
function fitColumns() {
  const count = state?.accounts.filter((a) => a.enabled).length || 1;
  const rem = parseFloat(getComputedStyle(document.documentElement).fontSize);
  const pad = getComputedStyle(view);
  const room = view.clientWidth - parseFloat(pad.paddingLeft) - parseFloat(pad.paddingRight);
  const fits = Math.min(6, count, Math.max(1, Math.floor((room + 16) / (23.5 * rem + 16))));
  let best = fits;
  for (let n = fits; n >= 1 && (room - 16 * (n - 1)) / n <= 36 * rem; n--) if ((n - (count % n)) % n < (best - (count % best)) % best) best = n;
  view.style.setProperty('--cols', best);
  view.dataset.cols = best;
}

/** 顶上那张小图:近 30 天每天一根,按工具分段 */
function allDays(daily) {
  const sum = (k) => daily.reduce((s, d) => s + (d.sources[k] || 0), 0);
  const all = daily.reduce((s, d) => s + d.total, 0);
  const keys = Object.keys(SOURCES).filter((k) => sum(k) > all * 0.02); // 很少用的几个并成「其他」,指着看还是分开的
  const max = Math.max(1, ...daily.map((d) => d.total));
  const partsOf = (d) => { const parts = keys.map((k) => ({ name: SOURCES[k].name, color: SOURCES[k].color, v: d.sources[k] || 0 })); return [...parts, { name: '其他', color: 'var(--axis)', v: d.total - parts.reduce((s, p) => s + p.v, 0) }].filter((p) => p.v > 0); };
  const rare = daily.some((d) => partsOf(d).at(-1)?.name === '其他');
  const legend = [...keys.map((k) => SOURCES[k]), ...rare ? [{ name: '其他', color: 'var(--axis)' }] : []];
  return h('div', { class: 'tile chart-tile' },
    h('div', { class: 'label' }, h('span', {}, '每天'), legend.length > 1 && h('span', { class: 'legend' }, legend.map((k) => h('span', {}, h('i', { style: `background:${k.color}` }), k.name)))),
    h('div', { class: 'days stack', role: 'img', 'aria-label': `近 30 天每天的 token,最多一天 ${tokens(max)}` }, daily.map((d) => tip(
      h('span', {}, partsOf(d).reverse().map((p) => h('i', { style: `height:${(p.v / max) * 100}%;background:${p.color}` }))),
      d.total > 0 ? [d.day, ...Object.keys(SOURCES).filter((k) => d.sources[k] > 0).map((k) => `${SOURCES[k].name}  ${tokens(d.sources[k])}`), `合计  ${tokens(d.total)} · 折算 ${usd(d.cost)}`].join('\n') : `${d.day}\n没有记录`))));
}

const foundActs = {
  close: async () => { found = null; if (state.settings.welcome) await api('/api/settings', { method: 'POST', body: { welcome: false } }); await load(true); },
  reload: () => load(true),
};
/** 找一找这台电脑上有什么,清单显示在额度页最上面 */
const findHere = act(async () => { found = await api('/api/found'); go('quota'); window.scrollTo(0, 0); });

// ---------- 哪个先查完就先更新哪个 ----------
/** 只换内容变了的那几块,没变的原样留着,正在放的动画和鼠标指着的提示都不打断。parts:[名字, 内容的样子, 怎么做出来] */
function keep(box, parts) {
  const had = new Map([...box.children].filter((el) => el.made).map((el) => [el.made.name, el]));
  const next = parts.map(([name, sig, make]) => {
    const old = had.get(name);
    if (old?.made.sig === sig) return old;
    const el = make();
    el.made = { name, sig };
    return el;
  });
  for (const el of [...box.children]) {
    if (next.includes(el)) continue;
    if (el.matches(':hover')) document.getElementById('tip').hidden = true;
    el.remove();
  }
  next.forEach((el, i) => { if (box.children[i] !== el) box.insertBefore(el, box.children[i] || null); });
}

const SHINE = 1300;
const seen = new Map(); // 每个账号上次显示的数字
const shining = new Map(); // 刚更新、特效还没放完的账号
/** 记下谁刚刚更新了。隔了一阵才回到这一页的不算,免得一打开就满屏都在闪 */
function noteFresh(accounts) {
  for (const a of accounts) {
    const was = seen.get(a.id);
    if (was && a.fetchedAt && a.fetchedAt !== was.at && Date.now() - a.fetchedAt < 10e3) shining.set(a.id, { since: performance.now(), used: was.used });
    seen.set(a.id, { at: a.fetchedAt, used: new Map(a.windows.map((w) => [w.id, w.usedPercent])) });
  }
}

/** 刚更新的卡片:一道光扫过去,额度条从旧的长度走到新的,数字跟着变。特效放到一半卡片又换了,就接着放 */
function shine(el, a) {
  const s = shining.get(a.id);
  const gone = s ? performance.now() - s.since : SHINE;
  if (gone >= SHINE || matchMedia('(prefers-reduced-motion: reduce)').matches) { shining.delete(a.id); return el; }
  const play = (node, frames, duration, easing = 'ease-out') => { const m = node.animate(frames, { duration, easing, fill: 'backwards' }); m.currentTime = gone; return m; };
  const band = h('i');
  const light = h('div', { class: 'shine', 'aria-hidden': 'true' }, band);
  el.append(light);
  play(light, [{ opacity: 0 }, { opacity: 1, offset: 0.15 }, { opacity: 1, offset: 0.5 }, { opacity: 0 }], SHINE, 'linear').onfinish = () => light.remove();
  play(band, [{ transform: 'translateX(-110%)' }, { transform: 'translateX(110%)' }], 900, 'cubic-bezier(.3,.1,.4,1)');
  const remaining = state.settings.display === 'remaining';
  const shown = (used) => (remaining ? 100 - used : used);
  for (const w of a.windows) {
    const row = el.querySelector(`[data-win="${CSS.escape(w.id)}"]`);
    const old = s.used.get(w.id);
    if (!row || old === undefined) continue;
    const [from, to] = [shown(old), shown(w.usedPercent)];
    play(row.querySelector('.meter i'), [{ width: `${from}%`, filter: 'brightness(1.5)' }, { width: `${to}%`, filter: 'none' }], 800);
    const num = row.querySelector('[data-num]');
    if (Math.round(from) === Math.round(to)) continue;
    const step = () => {
      const t = Math.min(1, (performance.now() - s.since) / 800);
      num.textContent = Math.round(from + (to - from) * (1 - (1 - t) ** 3));
      if (t < 1 && num.isConnected) requestAnimationFrame(step);
    };
    num.textContent = Math.round(from);
    requestAnimationFrame(step);
  }
  return el;
}

function renderQuota() {
  const accounts = state.accounts.filter((a) => a.enabled);
  const clockwork = [epoch, Math.floor(Date.now() / 30e3)]; // 每半分钟让倒计时走一次
  const look = (...of) => JSON.stringify([...clockwork, ...of]);
  noteFresh(accounts);
  const tile = (label, sum, extra = '') => h('button', { class: 'tile', title: '看消耗统计', onclick: () => go('stats') },
    h('div', { class: 'label' }, label), h('div', { class: 'value' }, sum ? tokens(sum.total) : '…'), h('div', { class: 'muted ellipsis' }, sum ? `折算 ${usd(sum.cost)}${extra}` : '正在统计'));
  const activeDays = summary?.daily.filter((d) => d.total > 0).length;
  fitColumns();
  const uses = usesPart(accounts) || [];
  const usesLook = look(details, accounts.map((a) => [a.id, a.provider, a.label, a.email]), state.settings);
  keep(view, [
    found && ['found', look(found, state.accounts), () => foundPanel(found, state, foundActs)],
    ['tiles', look(summary), () => h('div', { class: 'tiles top' }, tile('今天消耗', summary?.today), tile('近 7 天', summary?.week),
      tile('近 30 天', summary?.month, activeDays > 1 ? ` · 有用的 ${activeDays} 天平均 ${tokens(summary.month.total / activeDays)}` : ''), summary && allDays(summary.daily))],
    accounts.length ? ['cards', '', () => h('div', { class: 'cards' })] : ['empty', '', () => h('div', { class: 'empty' }, '还没有账号,去「账号」页添加一个')],
    ...uses.map((el, i) => [`uses${i}`, usesLook, () => el]),
  ].filter(Boolean));
  const cards = view.querySelector(':scope > .cards');
  if (cards) keep(cards, accounts.map((a) => [a.id, look(a, details[a.id], state.settings), () => shine(card(a), a)]));
}

// ---------- 账号页 ----------
let editing = ''; // 正展开编辑的账号,重画后保持展开
function renderAccounts() {
  const patch = act(async (id, body) => { await api(`/api/accounts/${id}`, { method: 'PATCH', body }); await load(true); });
  const rows = state.accounts.map((a) => {
    const provider = state.providers.find((p) => p.type === a.provider);
    const purse = a.balances.find((b) => b.spend);
    const spentWas = purse?.spend.total == null ? '' : purse.spend.total.toFixed(2);
    const spent = purse && h('input', { type: 'number', min: 0, step: 0.01, value: spentWas, placeholder: '照官网用量页填,之后自动往上加' });
    const editor = h('div', { class: 'form', hidden: editing !== a.id, style: 'width:100%' },
      !provider ? null : provider.login ? provider.fields.flatMap((f) => [h('label', {}, f.label), fieldInput(f, a.fields[f.key])]) : keyRows(provider, a),
      a.web && webRow(a),
      purse && [h('label', {}, `官网上的累计消费(${purse.currency})`), spent],
      h('div', { class: 'full' }, h('button', {
        class: 'btn primary small',
        onclick: () => { editing = ''; patch(a.id, { fields: readFields(editor), ...spent && spent.value !== spentWas ? { spent: spent.value === '' ? null : Number(spent.value) } : {} }); },
      }, '保存')));
    return h('div', { class: 'row', 'data-id': a.id, onpointerdown: (e) => lift(e, a.id) },
      h('span', { class: 'grip', title: '按住拖动,换顺序', 'aria-hidden': 'true' }, '⠿'),
      h('input', { type: 'checkbox', checked: a.enabled, 'aria-label': '启用', onchange: (e) => patch(a.id, { enabled: e.target.checked }) }),
      avatar(a.logo || a.provider, a.providerName, 'small'),
      h('input', { type: 'text', class: 'grow', value: a.label, disabled: state.settings.maskEmail, title: state.settings.maskEmail ? '账号正隐藏着,右上角关掉「隐藏账号」才能改名' : '', 'aria-label': '名称', onchange: (e) => patch(a.id, { label: e.target.value }) }),
      h('span', { class: 'row-tags', style: `--c:${DOTS[a.logo || a.provider] || 'var(--s4)'}` }, h('span', { class: 'chip' }, a.providerName), tierChips(a)),
      h('span', { class: 'muted grow' }, [a.email, a.error?.message].filter(Boolean).join(' · ')),
      h('span', { class: 'row-acts' },
      a.canLogin && h('button', { class: 'btn small', onclick: () => login(a.id) }, '登录'),
      h('button', { class: 'btn small', onclick: () => { editor.hidden = !editor.hidden; editing = editor.hidden ? '' : a.id; } }, '编辑'),
      h('button', {
        class: 'btn small danger',
        onclick: act(async () => {
          if (!confirm(`删除「${a.label}」?\n如果这个号是在本工具里登录的,保存的登录信息会一起删掉。`)) return;
          await api(`/api/accounts/${a.id}`, { method: 'DELETE' });
          await load(true);
        }),
      }, '删除'),
      h('button', { class: 'btn small', onclick: () => patch(a.id, { move: 'up' }), 'aria-label': '上移' }, '↑'),
      h('button', { class: 'btn small', onclick: () => patch(a.id, { move: 'down' }), 'aria-label': '下移' }, '↓')),
      editor);
  });
  view.replaceChildren(h('div', { class: 'board people' },
    h('section', { class: 'panel' }, h('h2', {}, '已添加的账号'),
      rows.length > 1 && h('p', { class: 'muted' }, '按住一行拖动,或者点 ↑ ↓ 换顺序。额度页和悬浮窗用同一个顺序。'), rows.length ? h('div', {}, rows) : h('div', { class: 'empty' }, '还没有账号')),
    addForm()));
}

function fieldInput(f, value = '') {
  if (f.options) {
    const s = h('select', { 'data-key': f.key }, f.options.map((o) => h('option', { value: o }, o === 'cn' ? '国内站' : o === 'global' ? '国际站' : o)));
    s.value = value || f.options[0];
    return s;
  }
  return h('input', { type: f.secret ? 'password' : 'text', 'data-key': f.key, value: value || '', placeholder: f.placeholder || '', autocomplete: 'off' });
}

// 已保存的密钥留空 = 不改,交上去时换成占位符,后台认得
const readFields = (root) => Object.fromEntries([...root.querySelectorAll('[data-key]')].map((el) => [el.dataset.key, el.dataset.saved && !el.value ? '••••••' : el.value]));

/** 用 Key 的平台要填的几行:登录方式(有几种时是一排按钮)、地址、密钥和「检查」。a 是正在编辑的账号 */
function keyRows(p, a = null) {
  const root = h('div', { class: 'form full keyform' });
  const result = h('div', { class: 'full check muted', role: 'status', hidden: true });
  const quiet = () => { result.hidden = true; };
  const tabs = p.fields.find((f) => f.tabs);
  const rows = [];
  const savedSite = a?.fields[tabs?.key] || '';
  let site = savedSite || tabs?.start || '';
  const pickSite = (id) => { site = id; quiet(); draw(); };
  const check = h('button', { class: 'btn', title: '只查账号和额度,不保存,也不花额度', onclick: act(async () => {
    check.disabled = true;
    result.hidden = false;
    result.className = 'full check muted';
    result.textContent = '正在检查…';
    try {
      const r = await api('/api/check', { method: 'POST', body: { provider: p.type, id: a?.id, fields: readFields(root) } });
      result.className = `full check ${r.ok ? 'muted' : 'bad'}`;
      result.textContent = r.text;
    } catch (e) { quiet(); throw e; } finally { check.disabled = false; }
  }) }, '⟳ 检查');
  const lastSecret = p.fields.findLast((f) => f.secret);
  for (const f of p.fields) {
    if (f.tabs) {
      const store = h('input', { type: 'hidden', 'data-key': f.key });
      const seg = h('div', { class: 'seg', role: 'group', 'aria-label': f.label }, f.tabs.map((t) => h('button', { type: 'button', 'data-site': t.id, onclick: () => pickSite(t.id) }, t.name)));
      const hint = h('small', { class: 'muted' });
      root.append(h('label', {}, f.label, hint), h('div', {}, seg, store));
      rows.push(() => {
        store.value = site;
        hint.textContent = f.tabs.find((t) => t.id === site)?.hint || '';
        for (const b of seg.children) { b.classList.toggle('on', b.dataset.site === site); b.setAttribute('aria-pressed', b.dataset.site === site); }
      });
      continue;
    }
    const input = fieldInput(f, f.secret ? '' : a?.fields[f.key]);
    input.addEventListener('input', () => {
      quiet();
      const other = f.secret && tabs?.tabs.find((t) => t.looks && new RegExp(t.looks, 'i').test(input.value));
      if (other && other.id !== site && tabs.tabs.find((t) => t.id === site)?.looks) pickSite(other.id);
    });
    const name = h('span', {}, f.label);
    const label = h('label', {}, name);
    if (f.secret && a?.keyHints?.[f.key]) {
      let cleared = false;
      const kept = h('small', { class: 'muted' }, `已保存(${a.keyHints[f.key]}),不改就留空 · `,
        h('button', { type: 'button', class: 'link', onclick: () => { cleared = true; kept.textContent = '点「保存」后清除'; quiet(); draw(); } }, '清除'));
      label.append(kept);
      // 换了登录方式,原来那家的密钥就不能带过去,要重新填
      rows.push(() => {
        const same = site === savedSite;
        kept.hidden = !same;
        if (same && !cleared) input.dataset.saved = '1'; else delete input.dataset.saved;
      });
    }
    const box = f === lastSecret ? h('div', { class: 'keyline' }, input, check) : input;
    root.append(label, box);
    rows.push(() => {
      const own = f.per?.[site];
      if (own) { name.textContent = own.label; input.placeholder = own.placeholder; }
      label.hidden = box.hidden = !!f.only && f.only !== site;
    });
  }
  root.append(result);
  const draw = () => rows.forEach((r) => r());
  draw();
  return root;
}

const WEB_STATES = {
  ok: '已登录', open: '登录窗口开着,登好后会自动关掉', signed_out: '没登录,或登录已过期',
  other: '网页登的是另一个账号,没有显示', fail: '没读到',
};
const webNote = ({ web, windows }) => {
  if (!web.on) return ['check', ''];
  const count = web.state === 'ok' && windows.find((w) => w.id === 'legacy')?.detail;
  const text = [WEB_STATES[web.state] || '正在读取…', count, web.why, web.state === 'fail' && (web.again ? '过一会儿自动再试' : '下次刷新再试')].filter(Boolean).join(' · ');
  return [`check ${['signed_out', 'other'].includes(web.state) ? 'bad' : 'muted'}`, text];
};
/** 账号页平时不重画(怕打断输入),只把网页登录的状态换成最新的 */
function freshenWeb() {
  for (const el of document.querySelectorAll('[data-web]')) {
    const a = state.accounts.find((x) => x.id === el.dataset.web);
    if (a?.web) [el.className, el.textContent] = webNote(a);
  }
}
/** 可选的网页登录:看 Takoma 旧模型今日张数。不登就不显示 */
function webRow(a) {
  const open = act(async () => {
    await api(`/api/accounts/${a.id}/login`, { method: 'POST' });
    toast('已打开浏览器窗口:用登录码登录 Takoma,登好后窗口会自动关掉');
    await load(true);
  });
  const off = act(async () => {
    if (!confirm('不再显示旧模型今日张数?\n这次网页登录会从本机删掉,登录码不受影响。')) return;
    await api(`/api/accounts/${a.id}/login`, { method: 'DELETE' });
    await load(true);
  });
  return [
    h('label', {}, '旧模型今日张数(可选)', h('small', { class: 'muted' }, '登录码查不到这个数,要在单独的浏览器窗口里登录一次 Takoma 网页。不登就不显示。登了显示在主页面卡片和悬浮窗展开后。')),
    h('div', { class: 'keyline' },
      h('button', { type: 'button', class: 'btn', onclick: open }, a.web.on ? '重新登录' : '登录 Takoma 网页'),
      a.web.on && h('button', { type: 'button', class: 'btn', onclick: off }, '不再显示'),
      h('small', { 'data-web': a.id, class: webNote(a)[0] }, webNote(a)[1])),
  ];
}

const findButton = () => h('button', { class: 'btn small', onclick: findHere }, '找一找这台电脑上的');

function addForm() {
  const body = h('div', { class: 'form' });
  const select = h('select', { onchange: () => draw() }, state.providers.map((p) => h('option', { value: p.type }, p.name)));
  const draw = () => {
    const p = state.providers.find((x) => x.type === select.value);
    const label = h('input', { type: 'text', placeholder: p.login ? '给它起个名字,例如 Claude Ultra' : '可以不填' });
    let mode = null;
    let dirInput = null;
    let fields = [];
    if (p.isolated) {
      fields = [h('div', { class: 'full muted' }, '添加后会弹出一个单独的浏览器窗口,在里面登录你的 Google 账号,看到用量页后关掉窗口即可。这个窗口和你平时用的浏览器分开。')];
    } else if (p.login) {
      mode = h('select', {},
        h('option', { value: 'new' }, '登录一个新账号(独立保存,不影响现有登录)'),
        h('option', { value: 'default' }, '使用本机当前登录的账号'),
        h('option', { value: 'dir' }, '指定一个已有的配置目录'));
      dirInput = fieldInput(p.fields[0]);
      const dirLabel = h('label', { hidden: true }, p.fields[0].label);
      dirInput.hidden = true;
      mode.addEventListener('change', () => { dirInput.hidden = dirLabel.hidden = mode.value !== 'dir'; });
      fields = [h('label', {}, '登录方式'), mode, dirLabel, dirInput];
    } else {
      fields = [keyRows(p)];
    }
    const submit = act(async () => {
      const useDefault = mode?.value === 'default';
      const payload = { provider: p.type, label: label.value, useDefault, fields: p.login ? (mode?.value === 'dir' ? readFields(body) : {}) : readFields(body) };
      if (mode?.value === 'dir' && !dirInput.value.trim()) return toast('请填写目录');
      const { id } = await api('/api/accounts', { method: 'POST', body: payload });
      if (mode?.value === 'new' || p.isolated) await login(id);
      else toast('已添加,正在查询');
      await load(true);
    });
    body.replaceChildren(h('label', {}, '平台'), select, h('label', {}, '名称'), label, ...fields,
      h('div', { class: 'full' }, h('button', { class: 'btn primary', onclick: submit }, '添加')));
  };
  draw();
  return h('section', { class: 'panel' }, h('div', { class: 'panel-head' }, h('h2', {}, '添加账号'), findButton()), body,
    h('p', { class: 'muted' }, 'Claude / Codex / Antigravity 走各自官方命令行登录,本工具不读取它们的令牌。Gemini 在单独的浏览器窗口里由你自己登录,本工具不读密码和 Cookie,只读用量页拿到的数字。API Key 只保存在本机数据目录里。'));
}

// ---------- 设置页 ----------
const DEFAULT_BAR = '#257de0';
let looks = null; // 皮肤参数和各家标准色,第一次打开设置时读

const cssColor = (c) => (c.length === 9 ? `#${c.slice(3)}${c.slice(1, 3)}` : c); // #AARRGGBB → #RRGGBBAA
const cssGradient = (colors, angle) => `linear-gradient(${angle + 90}deg, ${(colors.length > 1 ? colors : [colors[0], colors[0]]).map(cssColor).join(', ')})`;
function cssShadow(k) {
  if (!k) return '';
  const turn = (k.direction * Math.PI) / 180;
  const alpha = Math.round(k.opacity * 255).toString(16).padStart(2, '0');
  return `${(Math.cos(turn) * k.depth).toFixed(1)}px ${(-Math.sin(turn) * k.depth).toFixed(1)}px ${k.blur}px ${k.color}${alpha}`;
}

/** 一种悬浮窗样式的小样,用和悬浮窗同一组参数画 */
function skinTile(skin, s, pick) {
  const isDark = s.theme === 'dark' || (s.theme === 'auto' && matchMedia('(prefers-color-scheme: dark)').matches);
  const t = skin[isDark ? 'dark' : 'light'];
  const layers = [t.scan && `repeating-linear-gradient(${cssColor(t.scan)} 0 1px, transparent 1px 3px)`, t.sheen && cssGradient(t.sheen, 90), cssGradient(t.fill || [t.card], t.angle)].filter(Boolean);
  const bar = (width, color) => h('div', { class: 'skin-bar', style: `background:${cssColor(t.track)};border-radius:${t.bar ?? 9}px` }, h('i', { style: `width:${width}%;background:${color};border-radius:${t.bar ?? 9}px` }));
  const on = s.widget.skin === skin.id;
  return h('button', { class: `skin ${on ? 'on' : ''}`, 'aria-pressed': String(on), onclick: pick },
    h('span', { class: 'skin-stage' }, h('span', {
      class: 'skin-card',
      style: `background:${layers.join(',')};border-radius:${t.radius * 0.75}px;box-shadow:${[cssShadow(t.shadow), cssShadow(t.glow)].filter(Boolean).join(',') || 'none'};color:${t.ink};${t.blur ? 'backdrop-filter:blur(7px);' : ''}${t.font ? `font-family:${t.font};` : ''}${t.halo ? `text-shadow:0 0 3px ${cssColor(t.halo)};` : ''}`,
    },
    h('span', { class: 'skin-edge', style: `padding:${t.edgeWidth}px;background:${cssGradient(t.edge || [t.line], t.angle)}` }),
    h('span', { class: 'skin-line' }, h('b', {}, 'Claude'), h('b', {}, '72%')), bar(72, s.barColors.claude || t.ok),
    h('span', { class: 'skin-line' }, h('span', { style: `color:${t.ink2}` }, '5 小时'), h('b', { style: `color:${t.warn}` }, '18%')), bar(18, t.warn))),
    skin.name);
}

function renderSettings() {
  const readLooks = () => api('/api/looks').then((r) => { looks = r; if (tab === 'settings') renderSettings(); }).catch((e) => toast(e.message));
  if (!looks) readLooks();
  const s = state.settings;
  const save = act(async (body) => { await api('/api/settings', { method: 'POST', body }); await load(true); });
  const seg = (name, value, options, onchange) => h('div', { class: 'seg', role: 'group', 'aria-label': name }, options.map(([v, t]) =>
    h('button', { type: 'button', class: v === value ? 'on' : '', 'aria-pressed': String(v === value), onclick: () => v !== value && onchange(v) }, t)));
  /** 一项设置:名字、一句说明、控件 */
  const opt = (name, hint, control, kind = '') => h('div', { class: `opt ${kind}` }, h('div', {}, name, hint && h('small', {}, hint)), control);
  const toggle = (name, hint, value, onchange, kind = '') => h('label', { class: `opt ${kind}` }, h('span', {}, name, hint && h('small', {}, hint)),
    h('input', { type: 'checkbox', role: 'switch', class: 'switch', checked: value, onchange: (e) => onchange(e.target.checked) }));
  const group = (name) => h('div', { class: 'opt-group' }, name);
  const slide = (name, value, min, change, body, ...extra) => h('div', { class: 'slide' },
    h('input', { type: 'range', min, max: name === '悬浮窗大小' ? 200 : 100, step: 5, value, 'aria-label': name, oninput: (e) => { e.target.nextSibling.textContent = `${e.target.value}%`; live(body(Number(e.target.value))); }, onchange: (e) => change(Number(e.target.value)) }),
    h('span', { class: 'muted' }, `${value}%`), extra);
  const panel = (name, ...rows) => h('section', { class: 'panel' }, h('h2', {}, name), rows);

  const mine = state.accounts.filter((a, i, all) => a.enabled && all.findIndex((b) => b.enabled && b.provider === a.provider) === i); // 每家一个
  const colorOf = (a) => s.barColors[a.provider] || '';
  const preset = !mine.some(colorOf) ? 'blue' : looks && mine.every((a) => colorOf(a) === (looks.brand[a.provider] || '')) ? 'brand' : '';
  const now = looks?.skins.find((k) => k.id === s.widget.skin);
  const setClear = async (value) => { await save({ widget: { clear: { [now.id]: value } } }); readLooks(); };
  const look = panel('外观',
    group('主页面和悬浮窗'),
    opt('深浅色', '', seg('深浅色', s.theme, [['auto', '跟随系统'], ['light', '浅色'], ['dark', '深色']], (v) => save({ theme: v }))),
    opt('额度条显示', '', seg('额度条显示', s.display, [['remaining', '剩余多少'], ['used', '已用多少']], (v) => save({ display: v }))),
    opt('额度条颜色', '快用完时的黄色和红色不跟着变', seg('额度条颜色', preset, [['blue', '全部蓝色'], ['brand', '各家标准色']], (v) => save({ barPreset: v }))),
    mine.length > 0 && opt('单独改颜色', '', h('div', { class: 'picks' }, mine.map((a) => h('label', { title: a.provider === 'deepseek' ? 'DeepSeek 没有额度条,改的是每天花费的柱子' : '' },
      h('input', { type: 'color', class: 'swatch', value: colorOf(a) || DEFAULT_BAR, 'aria-label': `${a.providerName} 的颜色`, oninput: (e) => live({ barColors: { [a.provider]: e.target.value } }), onchange: (e) => save({ barColors: { [a.provider]: e.target.value } }) }), a.providerName))), 'tall'),
    state.widget.supported && [
      group('悬浮窗'),
      opt('样式', '', h('div', { class: 'skins', role: 'group', 'aria-label': '悬浮窗样式' }, looks ? looks.skins.map((k) => skinTile(k, s, () => save({ widget: { skin: k.id } }))) : '正在读取…'), 'tall'),
      opt('悬浮窗大小', '', slide('悬浮窗大小', s.widget.zoom, 70, (v) => save({ widget: { zoom: v } }), (v) => ({ widget: { zoom: v } }),
        s.widget.zoom !== 100 && h('button', { class: 'btn small', onclick: () => save({ widget: { zoom: 100 } }) }, '恢复 100%'))),
      now && opt('底色透明度', `只变底色,「${now.name}」单独记着`, slide('底色透明度', now.clear, 0, setClear, (v) => ({ widget: { clear: { [now.id]: v } } }),
        now.tuned && h('button', { class: 'btn small', onclick: () => setClear(null) }, '恢复默认'))),
      opt('整体不透明度', '连字一起变淡,鼠标移上去会变清楚', slide('整体不透明度', s.widget.opacity, 40, (v) => save({ widget: { opacity: v } }), (v) => ({ widget: { opacity: v } }))),
      opt('悬浮窗标题', '', h('input', { type: 'text', maxlength: 24, value: s.widget.title, placeholder: state.widget.defaultTitle, 'aria-label': '悬浮窗标题', title: '留空就用默认的', oninput: (e) => live({ widget: { title: e.target.value } }), onchange: (e) => save({ widget: { title: e.target.value } }) })),
    ]);

  const resident = state.widget.supported && panel('常驻显示',
    toggle('开机自动启动', '只启动后台和悬浮窗,不弹网页', state.autostart, act(async (v) => { await api('/api/autostart', { method: 'POST', body: { enabled: v } }); await load(true); })),
    toggle('桌面悬浮窗', '点账号展开全部额度,拖动换位置,右键有菜单', s.widget.window, (v) => save({ widget: { window: v } })),
    toggle('悬浮窗置顶', '', s.widget.topmost, (v) => save({ widget: { topmost: v } }), 'sub'),
    opt('悬浮窗位置', '', h('button', { class: 'btn small', onclick: () => save({ widget: { recall: true } }) }, '归位到主屏幕右下角'), 'sub'),
    toggle('托盘图标和提醒', '单击显示或隐藏悬浮窗,双击打开或关闭这个页面', s.widget.tray, (v) => save({ widget: { tray: v } })),
    toggle('任务栏额度', '上面是本周,下面是 5 小时或每日', s.widget.strip, (v) => save({ widget: { strip: v } })),
    s.widget.strip && [
      state.widget.strip === 'full' && h('div', { class: 'notice' }, '任务栏现在放不下,先藏起来了。关掉几个窗口会自己回来,也可以少选几个账号。'),
      state.widget.strip === 'error' && h('div', { class: 'notice bad' }, '没能放进任务栏。悬浮窗和托盘图标不受影响。'),
      opt('放在哪边', '放不下会自动换到另一边', seg('放在哪边', s.widget.stripSide, [['left', '靠左'], ['right', '靠右']], (v) => save({ widget: { stripSide: v } })), 'sub'),
      opt('显示哪些账号', '', h('div', { class: 'pick-chips', role: 'group', 'aria-label': '任务栏上显示哪些账号' }, state.accounts.filter((a) => a.enabled).map((a) => h('label', { style: tint(a.provider, a.logo) },
        h('input', { type: 'checkbox', checked: !s.widget.stripSkip.includes(a.id), onchange: (e) => save({ widget: { stripSkip: e.target.checked ? s.widget.stripSkip.filter((id) => id !== a.id) : [...s.widget.stripSkip, a.id] } }) }),
        avatar(a.logo || a.provider, a.providerName), a.label))), 'sub tall'),
    ],
    state.widget.error && h('div', { class: 'notice bad' }, `${state.widget.error},详情看数据目录里的 widget.log`));

  const number = (name, value, min, max, unit, change) => h('span', { class: 'unit' }, h('input', { type: 'number', value, min, max, 'aria-label': name, onchange: (e) => change(Number(e.target.value)) }), unit);
  const updates = panel('刷新和提醒',
    opt('自动刷新间隔', `所有 AI 一起查。有哪家限流就一起放慢,顺利了再缩回来${state.refresh.every > state.refresh.base ? `;现在是 ${state.refresh.every} 分钟一次` : ''}`, number('自动刷新间隔(分钟)', s.refreshEvery, 5, 240, '分钟', (v) => save({ refreshEvery: v }))),
    toggle('用量提醒', '快用完和恢复时弹通知', s.notify, async (v) => { if (v && 'Notification' in window) await Notification.requestPermission(); save({ notify: v }); }),
    opt('用到多少时提醒', '额度条也从这里开始变红', number('用到百分之多少提醒', s.notifyAt, 50, 100, '%', (v) => save({ notifyAt: v }))));

  const data = panel('数据和后台',
    toggle('隐藏账号', '截图用,只换这个页面上的名字、邮箱和 Key', s.maskEmail, (v) => save({ maskEmail: v })),
    toggle('联网更新价目表', '用来把 token 折算成钱', s.autoPrices, (v) => save({ autoPrices: v })),
    state.accounts.some((a) => a.provider === 'codex') && toggle('Codex 临时重置的消息', 'OpenAI 的 Tibo 在 X 上说的,从 tibosay.com 读,平时二十分钟一次。不发送你的任何信息', s.codexResets, (v) => save({ codexResets: v })),
    state.accounts.some((a) => a.billPage) && opt('账单下载到哪里', 'DeepSeek 官网导出的账单下载好会自动导入。系统的「下载」文件夹一直看着,存在别处就填上', h('input', { type: 'text', value: s.billDir, placeholder: '例如 D:\\账单', 'aria-label': '账单下载到哪里', onchange: (e) => save({ billDir: e.target.value }) }), 'tall'),
    opt('数据目录', state.dataDir, h('span')),
    opt('重启', '悬浮窗没反应或显示不对时用。几秒就好,设置和记录都不变', h('button', {
      class: 'btn',
      onclick: act(async () => { await api('/api/restart', { method: 'POST' }); toast('正在重启,几秒就好'); }),
    }, '重启整个工具')),
    opt('后台服务', '退出后悬浮窗和托盘也会一起关', h('button', {
      class: 'btn danger',
      onclick: act(async () => {
        if (!confirm(`退出后台服务?之后想用,${launchText(state)}。`)) return;
        await api('/api/quit', { method: 'POST' });
        state = null;
        gone(true);
        window.close(); // 独立窗口能关掉;浏览器标签页多半不让关,就留着上面的提示
      }),
    }, '退出后台服务')));

  const sync = panel('多台电脑合并',
    opt('同步文件夹', '每台电脑填同一个网盘或共享文件夹,留空就是不同步。只写 token 数、模型名、项目名和时间,没有对话内容。换文件夹或清空,会去掉从旧文件夹读来的记录', h('input', { type: 'text', value: s.sync.dir, placeholder: '例如 D:\\坚果云\\ai用量', 'aria-label': '同步文件夹', onchange: (e) => save({ sync: { dir: e.target.value } }) }), 'tall'),
    opt('这台电脑的名字', '', h('input', { type: 'text', value: s.sync.name, placeholder: state.hostName, 'aria-label': '这台电脑的名字', onchange: (e) => save({ sync: { name: e.target.value } }) })));

  const upstreams = h('textarea', { rows: 4, 'aria-label': '上游列表', value: s.proxy.upstreams.map((u) => `${u.name} ${u.url}`).join('\n') });
  upstreams.textContent = upstreams.value;
  const proxy = panel('本地代理',
    toggle('开启', '让没有日志的工具也能记 token 和速度,不保存内容和密钥', s.proxy.enabled, (v) => save({ proxy: { enabled: v } })),
    opt('上游', `每行一个:名字 地址。然后把别的工具里的 API 地址换成 ${state.proxyBase}名字,后面的路径照旧,例如 ${state.proxyBase}deepseek/v1`, h('div', {}, upstreams, h('button', {
      class: 'btn small',
      onclick: () => save({ proxy: { upstreams: upstreams.value.split('\n').map((l) => l.trim()).filter(Boolean).map((l) => { const [name, ...rest] = l.split(/\s+/); return { name, url: rest.join('') }; }) } }),
    }, '保存上游')), 'tall'));

  for (const el of [sync, proxy]) el.classList.add('later'); // 只有一列时,少用的排到后面
  const prices = h('section', { class: 'panel full last' }, h('h2', {}, '模型单价'));
  fillPrices(prices).catch((e) => toast(e.message));
  view.replaceChildren(h('div', { class: 'board' },
    h('div', { class: 'stackup' }, [look, sync]), h('div', { class: 'stackup' }, [resident, updates, data, proxy].filter(Boolean)), prices));
}

const PRICE_SOURCE = { custom: '你改的', builtin: '内置价(价目表里没有)', table: '公开价目表', local: '本地模型', none: '没有价格' };

let allPrices = false;
async function fillPrices(panel) {
  const rows = await api('/api/prices');
  const fields = [['input', '输入'], ['output', '输出'], ['cacheRead', '缓存读取'], ['write5m', '缓存写入'], ['write1h', '写入(1 小时)']];
  const save = act(async (model, price) => {
    await api('/api/prices', { method: 'POST', body: { model, price } });
    toast(price ? '已保存' : '已恢复默认价');
    const next = h('section', { class: 'panel full last' }, h('h2', {}, '模型单价'));
    await fillPrices(next);
    panel.replaceWith(next);
    loadSummary();
  });
  const body = (allPrices ? rows : rows.slice(0, 8)).map((r) => {
    const inputs = fields.map(([key, label]) => h('input', {
      type: 'number', min: 0, step: 'any', class: 'price', value: r.price ? r.price[key] : '', 'aria-label': `${r.model} ${label}`,
    }));
    const button = h('button', { class: 'btn small', disabled: true, onclick: () => save(r.model, Object.fromEntries(fields.map(([key], i) => [key, inputs[i].value]))) }, '保存');
    for (const el of inputs) el.addEventListener('input', () => { button.disabled = false; });
    return h('tr', {},
      h('td', {}, r.model, h('div', { class: 'muted' }, `${PRICE_SOURCE[r.source]}${r.as ? ` · 按 ${r.as} 估算` : ''}${r.tiered ? ' · 超长上下文另计' : ''}${r.halfOff ? ' · 空闲时段半价' : ''}${r.tokens ? ` · 用过 ${tokens(r.tokens)}` : ''}`)),
      inputs.map((el) => h('td', {}, el)),
      h('td', {}, button, r.source === 'custom' && h('button', { class: 'btn small', onclick: () => save(r.model, null) }, '恢复默认')));
  });
  panel.append(
    h('p', { class: 'muted' }, '美元 / 百万 token。改过并保存的模型按你填的价算,不再区分超长上下文、优先档和 DeepSeek 的空闲时段。缓存读取、写入不填就按输入价。'),
    h('div', { class: 'table-wrap' }, h('table', {},
      h('thead', {}, h('tr', {}, ['模型', ...fields.map((f) => f[1]), ''].map((t) => h('th', {}, t)))),
      h('tbody', {}, body))),
    ...rows.length > 8 ? [h('button', { class: 'btn small more', onclick: act(async () => { allPrices = !allPrices; panel.replaceChildren(panel.firstChild); await fillPrices(panel); }) }, allPrices ? '只看前 8 个' : `显示全部 ${rows.length} 个模型`)] : []);
}

// ---------- 通用 ----------
function notify() {
  // 悬浮窗开着时由托盘提醒,网页不重复弹
  if ((state.widget.running && state.settings.widget.tray) || !state.settings.notify || !('Notification' in window) || Notification.permission !== 'granted') return;
  for (const a of state.accounts.filter((x) => x.enabled)) {
    for (const w of mainOf(a.windows)) {
      if (w.usedPercent < state.settings.notifyAt) continue;
      const key = `n|${a.id}|${w.id}|${w.resetsAt ? Math.round(w.resetsAt / 600e3) : ''}`;
      if (localStorage.getItem(key)) continue;
      localStorage.setItem(key, '1');
      new Notification(`${a.label} 快用完了`, { body: `${w.label} 已用 ${Math.round(w.usedPercent)}%`, icon: 'icon.png' });
    }
  }
}

function paint(force = false) {
  if (!state) return;
  for (const b of document.querySelectorAll('nav button')) b.classList.toggle('on', b.dataset.tab === tab);
  document.getElementById('scanState').textContent = state.scan.running && state.scan.total ? `扫描记录 ${state.scan.done}/${state.scan.total}` : '';
  document.getElementById('refreshAll').classList.toggle('spin', state.accounts.some((a) => a.loading));
  const { every, base, nextAt } = state.refresh;
  document.getElementById('refreshAll').title = `每 ${every} 分钟自动刷新${every > base ? '(刚被限流过,暂时放慢)' : ''},下次 ${clock(nextAt)}`;
  const floating = document.getElementById('toggleWidget');
  floating.hidden = !state.widget.supported;
  floating.classList.toggle('on', state.settings.widget.window);
  floating.setAttribute('aria-pressed', state.settings.widget.window);
  const { latest, mode, manual, failed, installed } = state.update;
  const newer = document.getElementById('newer');
  newer.hidden = !latest || (installed && mode === 'silent' && !manual && !failed); // 会自己换上的不用说
  if (latest) newer.textContent = `有新版 ${latest.version}`;
  if (state.settings.theme === 'auto') delete document.documentElement.dataset.theme;
  else document.documentElement.dataset.theme = state.settings.theme;
  if (tab === 'quota') {
    if (dragging) return;
    // 数据没变就不重绘,避免闪烁;每半分钟让倒计时走一次
    const sig = JSON.stringify([state.accounts, state.settings, details, summary?.today.total, Math.floor(Date.now() / 30e3)]);
    if (force) epoch++;
    if (force || sig !== lastPaint) { lastPaint = sig; renderQuota(); }
  } else if (force) {
    if (tab === 'accounts') renderAccounts();
    else if (tab === 'settings') renderSettings();
    else if (tab === 'help') renderHelp(view, state, { save: saveSettings, reload: () => load(true), go, find: findHere });
    else renderStats(view, state).catch((e) => toast(e.message));
  } else if (tab === 'accounts') freshenWeb();
  else if (tab === 'help') {
    const sig = JSON.stringify(state.update);
    if (sig !== lastPaint) { lastPaint = sig; document.getElementById('about') && paint(true); }
  }
}

let missed = 0;
let launch = ''; // 怎么重新打开这个工具
/** 后台退出后盖一层提示,免得看着旧数字以为还是新的;后台回来了自动撤掉 */
function gone(yes) {
  const shown = document.getElementById('gone');
  if (!yes) shown?.remove();
  else if (!shown) document.body.append(h('div', { id: 'gone', role: 'alert' }, h('div', {}, h('b', {}, '工具已退出'), h('span', { class: 'muted' }, `额度不会再更新,这个窗口可以关掉了。${launch}后,这里会自动恢复。`))));
}

const ALIVE = { on: '后台运行中', wait: '连不上后台,正在重试', off: '后台已停止' };
/** 右上角那盏灯:后台到底在不在跑,看这几秒问不问得到它 */
function alive(kind) {
  const el = document.getElementById('alive');
  el.className = `alive ${kind}`;
  el.lastElementChild.textContent = ALIVE[kind];
  el.title = kind === 'on' ? `后台从 ${clock(state.startedAt)} 开始运行,关掉这个窗口也会继续` : kind === 'off' ? `额度不会再更新。${launch}就会恢复` : '';
}

/** 截图用:账号名换成平台名加编号。只换这个网页上显示的,存着的名字不动 */
function hideNames(s) {
  const on = s.settings.maskEmail;
  const button = document.getElementById('hideNames');
  button.classList.toggle('on', on);
  button.setAttribute('aria-pressed', on);
  if (!on) return;
  const brand = (a) => (a.logo === 'takoma' ? 'Takoma' : a.providerName);
  const names = new Map(s.accounts.map((a) => {
    const same = s.accounts.filter((x) => brand(x) === brand(a));
    return [a.label, `${brand(a)}${same.length > 1 ? ` ${same.indexOf(a) + 1}` : ''}`];
  }));
  for (const a of s.accounts) { a.label = names.get(a.label); a.duplicateOf &&= names.get(a.duplicateOf) || '另一个账号'; }
}

let instance = null;
let touchedAt = Date.now();
for (const type of ['pointermove', 'pointerdown', 'wheel', 'keydown']) window.addEventListener(type, () => { touchedAt = Date.now(); }, { passive: true, capture: true });
/** 网页更新过:挑没人看的时候重新载入,回到原来的位置 */
function renew() {
  const typing = /^(INPUT|SELECT|TEXTAREA)$/.test(document.activeElement?.tagName);
  if (typing && document.hasFocus()) return false;
  if (!document.hidden && Date.now() - touchedAt < 15e3) return false;
  sessionStorage.setItem('aiq.scroll', window.scrollY);
  location.reload();
  return true;
}
/** after:手上这份的版本号。带着它去问,没变化后台会先扣着不回(最多 4 秒),一有变化马上回 */
async function load(force = false, after = 0) {
  try {
    const next = await api(`/api/state${after ? `?after=${after}` : ''}`);
    missed = 0;
    // 同时问了两次,晚到的可能反而是旧的
    if (!state || next.startedAt !== state.startedAt || next.rev >= state.rev) { state = next; hideNames(state); }
    gone(false);
    alive('on');
    launch = launchText(state);
    instance ??= state.instance;
    if (instance !== state.instance && renew()) return;
    const nav = state.nav?.id || 0;
    if (billsSeen !== null && state.bills !== billsSeen) { billNotes.clear(); loadSummary(); } // 后台自动导了一份账单
    billsSeen = state.bills;
    if (navSeen !== null && nav > navSeen) go(state.nav.tab);
    navSeen = nav;
    paint(force);
    notify();
  } catch {
    if (++missed >= 3) gone(true); // 偶尔一次连不上不算,重启后台也只要几秒
    if (missed >= 2) alive(missed >= 3 ? 'off' : 'wait'); // 更新时后台会空一下,只漏一次不吭声
  }
}

async function loadSummary() {
  try { [summary, details] = await Promise.all([api('/api/stats?days=30'), api('/api/details')]); paint(); } catch {}
}

function go(name) {
  tab = name;
  lastPaint = '';
  document.getElementById('tip').hidden = true;
  history.replaceState(null, '', '#' + tab);
  if (instance && state && instance !== state.instance) return location.reload(); // 反正要换页,顺便换成新的
  paint(true);
}

for (const b of document.querySelectorAll('nav button')) b.addEventListener('click', () => go(b.dataset.tab));
document.getElementById('refreshAll').addEventListener('click', () => refresh());
document.getElementById('hideNames').addEventListener('click', () => saveSettings({ maskEmail: !state.settings.maskEmail }));
document.getElementById('toggleWidget').addEventListener('click', () => saveSettings({ widget: { window: !state.settings.widget.window } }));
document.getElementById('newer').addEventListener('click', () => go('help'));
// 1–5 切页,R 全部刷新
document.addEventListener('keydown', (e) => {
  if (!state || e.ctrlKey || e.metaKey || e.altKey || /^(INPUT|SELECT|TEXTAREA)$/.test(e.target.tagName)) return;
  if (TABS[Number(e.key) - 1]) go(TABS[Number(e.key) - 1]);
  else if (e.key === 'r' || e.key === 'R') refresh();
});

new ResizeObserver(() => fitColumns()).observe(view);
await load(true);
if (state?.settings.welcome) api('/api/found').then((r) => { found = r; paint(true); }).catch(() => {});
await loadSummary();
const spot = Number(sessionStorage.getItem('aiq.scroll'));
if (spot) { sessionStorage.removeItem('aiq.scroll'); window.scrollTo(0, spot); }
window.addEventListener('focus', () => state && load()); // 被拉到前台时马上看一眼
document.addEventListener('visibilitychange', () => state && !document.hidden && load());
/** 一直等着后台的变化;连不上,或者窗口没人看时,四秒问一次 */
(async () => {
  for (;;) {
    const slow = !state?.rev || missed || document.hidden;
    await new Promise((go) => setTimeout(go, slow ? 4000 : 50));
    await load(!state, slow ? 0 : state.rev);
  }
})();
setInterval(() => state && loadSummary(), 60e3);
