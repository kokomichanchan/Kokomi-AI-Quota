// 网页和桌面悬浮窗共用的格式化与判断,纯函数,不碰 DOM

export function tokens(v) {
  if (!v) return '0';
  if (v >= 1e8) return Number((v / 1e8).toFixed(v >= 1e10 ? 0 : 2)) + ' 亿';
  if (v >= 1e4) return (v / 1e4).toFixed(v >= 1e6 ? 0 : 1) + ' 万';
  return Math.round(v).toLocaleString();
}

export const usd = (v) => '$' + (v >= 1000 ? Math.round(v).toLocaleString() : v.toFixed(2));

export function money(amount, currency) {
  if (amount === null || amount === undefined) return currency === '无限' ? '无限' : '—';
  const sign = currency === 'CNY' ? '¥' : currency === 'USD' ? '$' : '';
  const whole = Number.isInteger(Math.round(amount * 100) / 100); // 整数不带小数点,别的都写满两位:¥7.80
  return sign + amount.toLocaleString(undefined, { minimumFractionDigits: sign && !whole ? 2 : 0, maximumFractionDigits: 2 }) + (sign ? '' : ' ' + (currency || ''));
}

/** 余额怎么写:名字本身就是单位的(Anlas)只写数字,后面由界面补上它的图标 */
export const amountText = (b) => (b.currency && b.label === b.currency ? money(b.amount, '').trim() : money(b.amount, b.currency));

export function duration(ms) {
  const min = Math.max(0, Math.round(ms / 60e3));
  if (min >= 1440) return `${Math.floor(min / 1440)} 天 ${Math.floor((min % 1440) / 60)} 小时`;
  if (min >= 60) return `${Math.floor(min / 60)} 小时 ${min % 60} 分`;
  return `${min} 分钟`;
}

/** 匀速恢复的额度(NovelAI 的 V5)每天恢复多少 */
export const rateText = (w) => (w.perDay > 0 ? `每天恢复 ${Math.round(w.perDay * 10) / 10}%${w.perDayText ? `(${w.perDayText})` : ''}` : '');

/** 今天 01:18 / 明天 09:00 / 1/3 22:00 */
export function clock(ts, now = Date.now()) {
  const d = new Date(ts);
  const hm = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
  const day = d.toDateString();
  if (day === new Date(now).toDateString()) return `今天 ${hm}`;
  if (day === new Date(now + 86400e3).toDateString()) return `明天 ${hm}`;
  return `${d.getMonth() + 1}/${d.getDate()} ${hm}`;
}

export const ago = (ts, now = Date.now()) => (now - ts < 60e3 ? '刚刚' : duration(now - ts) + '前');

/** 地方小时用的短写法:刚刚 / 14 分钟前 / 3 小时前 / 2 天前 */
export function agoShort(ts, now = Date.now()) {
  const min = Math.floor((now - ts) / 60e3);
  return min < 1 ? '刚刚' : min < 60 ? `${min} 分钟前` : min < 1440 ? `${Math.floor(min / 60)} 小时前` : `${Math.floor(min / 1440)} 天前`;
}

/**
 * 和“匀速使用”比快慢。elapsed 是周期已过的百分比,projected 是照这个节奏到重置时会用掉多少。
 * 周期刚开始(不到 5%)样本太少,不下结论。
 */
export function paceOf(w, now = Date.now()) {
  if (!w.periodMs || !w.resetsAt || w.resetsAt <= now) return null;
  const passed = Math.min(1, Math.max(0, 1 - (w.resetsAt - now) / w.periodMs));
  const used = w.usedPercent;
  const projected = passed > 0 ? used / passed : 0;
  let status = null;
  if (used >= 100) status = 'over';
  else if (used <= 0) status = 'good';
  else if (passed >= 0.05) status = projected <= 80 ? 'good' : projected <= 100 ? 'tight' : 'over';
  const runsOutAt = status === 'over' && used < 100 ? now + ((100 - used) / used) * passed * w.periodMs : null;
  return { elapsed: passed * 100, status, projected, runsOutAt };
}

export const severityOf = (w, notifyAt) => (w.usedPercent >= notifyAt ? 'crit' : w.usedPercent >= 70 ? 'warn' : 'ok');

/** 额度名字旁边的小标签;没什么要提醒的返回 null */
export function badgeOf(w, notifyAt, now = Date.now()) {
  if (w.resetsAt && w.resetsAt <= now) return null;
  if (w.usedPercent >= 100) return { tone: 'crit', text: '已用完' };
  if (w.usedPercent >= notifyAt) return { tone: 'crit', text: '快用完' };
  return paceOf(w, now)?.status === 'over' ? { tone: 'warn', text: '偏快' } : null;
}

/** 一句话预测:什么时候用完,或者到重置时还剩多少 */
export function outlookOf(w, remaining, now = Date.now()) {
  if ((w.resetsAt && w.resetsAt <= now) || w.usedPercent >= 100 || w.usedPercent <= 0) return null;
  if (w.exhaustAt) return { tone: 'crit', text: `按最近速度,${clock(w.exhaustAt, now)} 用完` };
  const p = paceOf(w, now);
  if (!p?.status) return null;
  if (p.status === 'over') return { tone: 'warn', text: `照这个节奏,${clock(p.runsOutAt, now)} 用完` };
  const left = Math.max(0, Math.round(100 - p.projected));
  return { tone: '', text: remaining ? `到重置时预计还剩 ${left}%` : `到重置时预计用掉 ${100 - left}%` };
}

/** 余额的状态:用完了、按最近的花法撑不过三天、正常 */
export const balanceLevel = (b) => (!b.track ? 'ok' : b.amount <= 0 ? 'crit' : b.spend?.daysLeft != null && b.spend.daysLeft < 3 ? 'warn' : 'ok');

export const spanText = (s) => `近 ${Math.max(1, Math.round(s.days))} 天`;

/**
 * 余额类账号的花费,只写余额变化能算准的:记录还没盖满那段时间就是“—”。
 * total 以用户照官网填的累计数为起点,没填也是“—”
 */
export function spendCells(b, short = false) {
  const s = b.spend;
  // short:悬浮窗一列只放得下六七个字,大数少写几位小数
  const cash = (v) => money(!short || v < 1000 ? v : Math.round(v), b.currency);
  return {
    today: s.fullDay ? cash(s.today) : '—',
    week: s.fullWeek ? cash(s.week) : '—',
    month: s.fullMonth ? cash(s.month) : '—',
    total: s.total == null ? '—' : cash(s.total),
  };
}

/** 余额下面那一句;还没什么可说的返回空 */
export function spendText(b) {
  const s = b.spend;
  if (!s) return '';
  if (s.days < 1) return s.week > 0 ? `刚开始记录,已花 ${money(s.week, b.currency)}` : '';
  if (s.week <= 0) return `${spanText(s)}没有花费`;
  return `${spanText(s)}花 ${money(s.week, b.currency)}`;
}

const DAY = 86400e3;
/** 一项额度多长时间重置一次;API Key 类的平台没给周期长度,看名字 */
export const spanOf = (w) => w.periodMs || (/小时/.test(w.label) ? 5 * 3600e3 : /周/.test(w.label) ? 7 * DAY : /本月|每月/.test(w.label) ? 30 * DAY : /每日|今日/.test(w.label) ? DAY : null);

/**
 * 全工具统一的先后:周期长的在前(上面、左边),短的在后(下面、右边),也就是先本周、后 5 小时。
 * 各家接口给的顺序不一样,都从这里过一遍。成组的(反重力的 Gemini 和 Claude/GPT、Codex 里单独计的模型)先分组再排
 */
export function inOrder(windows) {
  const groupOf = (w) => (w.aux ? 'aux' : w.group || '');
  const groups = [...new Set(windows.map(groupOf))].sort((a, b) => (a === 'aux') - (b === 'aux'));
  const length = (w) => spanOf(w) ?? ('fullAt' in w ? Infinity : 0); // 匀速恢复的(NovelAI 的 V5)是主要那项,排最前;看不出周期的排最后
  return groups.flatMap((g) => windows.filter((w) => groupOf(w) === g).sort((a, b) => (length(a) === length(b) ? 0 : length(b) > length(a) ? 1 : -1)));
}

/** 缩略显示和提醒看的那几项:附带额度(反重力的 Claude/GPT)不算;只有附带额度时照常看 */
export const mainOf = (windows) => {
  const main = windows.filter((w) => !w.aux);
  return main.length ? main : windows;
};

/** 档位已经单独放在框里时,名字末尾就不再重复一遍:“Claude Max” + [Max] 显示成 “Claude” + [Max] */
export function titleOf(label, plan, scale) {
  const end = [scale && `${plan} ${scale}`, scale && `${plan}${scale}`, plan].find((e) => e && label.toLowerCase().endsWith(e.toLowerCase()));
  if (!end) return label;
  const rest = label.slice(0, -end.length);
  return /[\s·_-]$/.test(rest) ? rest.replace(/[\s·_-]+$/, '') || label : label;
}

/** 指着倍率时的说明:带 x 的是用量倍数,不带的是月费(ChatGPT Pro 100 / 200 / 500) */
export const scaleHint = (scale) => (/x$/i.test(scale) ? `每周用量是 Pro 的 ${parseFloat(scale)} 倍` : `每月 $${scale} 的那一档`);

/** 官方限时加倍的小标签:双倍 / 3 倍 */
export const boostText = (b) => (b.times === 2 ? '双倍' : `${b.times} 倍`);

/** Tibo 的原话。他在美国西岸,说的今天、明天不是这里的 */
export const saidText = (r) => (r.text ? `「${r.text}」${/[今明后]天|今晚|tonight|today|tomorrow/i.test(r.text) ? '(美国时间)' : ''}` : '');

/** Codex 预告的下一次重置大概什么时候:说了准点写准点,没说的写网站推测的那一段,都没有就是“时间没说” */
export function comingText(next, now = Date.now()) {
  if (next.due) return clock(next.due, now);
  if (!next.from || !next.to) return '时间没说';
  const [from, to] = [clock(next.from, now), clock(next.to, now)];
  return `约 ${from} – ${from.split(' ')[0] === to.split(' ')[0] ? to.split(' ')[1] : to}`;
}

/**
 * 预告的倒计时。说了准点的数到那一刻;只有一段推测时间的,先数到最早,再数到最晚。
 * 每段 { at: 数到什么时候, name, lead: 写在前面的字 },都数完了写 end;连大概时间都没有的返回 null
 */
export function countOf(next) {
  const name = '预告重置';
  if (next.due) return { steps: [{ at: next.due, name, lead: '还有' }], end: { name, text: '到点了,等消息' } };
  if (!next.from || !next.to) return null;
  return {
    steps: [{ at: next.from, name, lead: '最早还有' }, { at: next.to, name: '随时会重置', lead: '最晚还有' }],
    end: { name, text: '比推测的晚,还没消息' },
  };
}

/** 倒计时现在该写什么(悬浮窗自己照这个数,见 widget.ps1 的 Step-Counts) */
export function countNow(count, now = Date.now()) {
  const step = count.steps.find((s) => s.at > now);
  if (!step) return { name: count.end.name, lead: count.end.text, time: '' };
  const left = Math.ceil((step.at - now) / 1000);
  const two = (n) => String(Math.floor(n)).padStart(2, '0');
  const days = Math.floor(left / 86400);
  return { name: step.name, lead: step.lead, time: `${days ? `${days} 天 ` : ''}${two((left % 86400) / 3600)}:${two((left % 3600) / 60)}:${two(left % 60)}` };
}

const LOGOS = { claude: 'claude.svg', codex: 'codex.svg', antigravity: 'antigravity.png', gemini: 'gemini.png', deepseek: 'deepseek.svg', moonshot: 'kimi.svg', kimicode: 'kimi.svg', zhipu: 'zai.svg', minimax: 'minimax.svg', openrouter: 'openrouter.png', novelai: 'novelai.svg', takoma: 'takoma.png' };
const BLACK_LOGOS = new Set(['codex.svg', 'kimi.svg', 'zai.svg', 'novelai.svg']); // 本身是黑色的,跟着文字颜色走,深色底上才看得见

/** 这个平台的 logo(web/logos 里的文件名);没有图的返回 null */
export const logoOf = (provider) => (LOGOS[provider] ? { file: LOGOS[provider], mono: BLACK_LOGOS.has(LOGOS[provider]) } : null);

/** 账号里最紧张的那一项(已经过了重置时间、还没刷新的不算) */
export function tightestOf(windows, now = Date.now()) {
  const pool = mainOf(windows);
  const live = pool.filter((w) => !w.resetsAt || w.resetsAt > now);
  return (live.length ? live : pool).reduce(
    (worst, w) => (!worst || w.usedPercent > worst.usedPercent || (w.usedPercent === worst.usedPercent && w.resetsAt > worst.resetsAt) ? w : worst), null);
}

/** 显示的是旧数据:查询一直失败超过半小时,或重置时间过了五分钟还没拿到新的 */
export const staleOf = (a, now = Date.now()) => !!a.fetchedAt
  && ((!!a.error && now - a.fetchedAt > 30 * 60e3) || a.windows.some((w) => w.resetsAt && w.resetsAt < now - 5 * 60e3 && a.fetchedAt < w.resetsAt));
