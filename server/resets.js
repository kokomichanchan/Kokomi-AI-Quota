// Codex 的临时重置:OpenAI 管 Codex 的 Tibo(@thsottiaux)不定期给大家清零额度,消息只发在 X 上。
// X 不登录读不了,这里用 tibosay.com 整理好的公开接口(它的条款写明可以给状态栏小工具用),平时二十分钟看一次。
// 请求里不带任何本机信息。它不是官方的,所以再拿自己的额度记录核对:这个号到底收到没有
import fs from 'node:fs';
import path from 'node:path';
import { DATA_DIR } from './store.js';

const FROM = process.env.AIQ_RESETS_FROM || 'https://tibosay.com/api/codex/v1';
const STATE = path.join(DATA_DIR, 'codex-resets.json');
const MIN = 60e3;
const HOUR = 60 * MIN;
const KEEP = 6;

const when = (text) => { const at = Date.parse(text ?? ''); return Number.isFinite(at) ? at : null; };
/** X 的帖子编号里就带着发出的时间 */
const postedAt = (url) => { const id = /\/status\/(\d{16,20})$/.exec(url)?.[1]; return id ? Number((BigInt(id) >> 22n) + 1288834974657n) : null; };
/** 去掉开头 @ 的人和短链接,只留他说的话 */
const words = (text) => {
  const said = String(text || '').replace(/https?:\/\/\S+/g, '').replace(/\s+/g, ' ').trim().replace(/^(@\w+\s+)+/, '').trim();
  return said.length > 90 ? `${said.slice(0, 88)}…` : said;
};

function readPost(r) {
  const url = /^https:\/\/x\.com\/\w+\/status\/\d+$/.test(r?.source?.url) ? r.source.url : '';
  const at = postedAt(url) ?? when(r?.announced_at);
  if (!r?.id || !at) return null;
  return { id: String(r.id), at, banked: /bank/i.test(r.reset_type), text: words(r.text_zh || r.text), url };
}

/** 接口给的内容 → 只留要用的:最近几次,和已经说好的下一次 */
export function readNews(status, resets) {
  const data = status?.data;
  if (!data || typeof data !== 'object') throw new Error('重置消息的格式变了');
  const past = [data.latest_reset, ...(Array.isArray(resets?.data) ? resets.data : [])].filter((r) => r?.status === 'executed').map(readPost).filter(Boolean);
  const last = [...new Map(past.map((p) => [p.id, p])).values()].sort((a, b) => b.at - a.at).slice(0, KEEP);
  const plan = data.scheduled_reset?.status === 'scheduled' ? readPost(data.scheduled_reset) : null;
  // 只说了“明天”没说几点的,用网站推测的那一段;没人宣布、纯靠概率猜的不要
  const guess = data.oracle?.mode === 'scheduled' ? data.oracle : {};
  const next = plan && !(last[0]?.at > plan.at) ? {
    ...plan, due: when(data.scheduled_reset.scheduled_for), from: when(guess.windowStartUtc), to: when(guess.windowEndUtc),
    until: when(data.active_watch?.expires_at) ?? plan.at + 48 * HOUR,
  } : null;
  return { last, next };
}

export class ResetNews {
  constructor(app) {
    this.app = app;
    this.news = { last: [], next: null, at: 0 };
    this.askedAt = 0;
    try { const saved = JSON.parse(fs.readFileSync(STATE, 'utf8')); if (Array.isArray(saved.last)) this.news = saved; } catch {}
  }

  get wanted() {
    const { config } = this.app;
    return config.settings.codexResets && config.accounts.some((a) => a.enabled && a.provider === 'codex');
  }

  start() {
    const go = () => this.check().catch((e) => console.error('Codex 重置消息:', e.message));
    setTimeout(go, 3000).unref();
    setInterval(go, MIN).unref();
  }

  /** 预告的时间已经到了(或进了推测的那一段),还没听说重置 */
  get due() { const { next } = this.news; return !!next && Date.now() > (next.due ?? next.from ?? Infinity) && Date.now() < next.until; }

  /** 平时二十分钟看一次,预告的时间到了就十分钟一次;用户点了刷新的话,五分钟内看过才不看 */
  async check(byHand = false) {
    if (!this.wanted || this.busy || Date.now() - this.askedAt < (byHand ? 5 : this.due ? 10 : 20) * MIN) return;
    this.busy = true;
    this.askedAt = Date.now();
    const ask = async (what) => {
      const res = await fetch(FROM + what, { signal: AbortSignal.timeout(20000), headers: { 'User-Agent': 'Kokomi-AI-Quota', Accept: 'application/json' } });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      return res.json();
    };
    try {
      const status = await ask('/status');
      // 以前那几次只在有新的一次时才重新要
      const known = this.news.last.length > 1 && this.news.last.some((p) => p.id === String(status?.data?.latest_reset?.id));
      const { last, next } = readNews(status, known ? null : await ask(`/resets?limit=${KEEP}`));
      const all = new Map([...this.news.last, ...last].map((p) => [p.id, p]));
      this.news = { last: [...all.values()].sort((a, b) => b.at - a.at).slice(0, KEEP), next, at: Date.now() };
      fs.writeFileSync(STATE + '.tmp', JSON.stringify(this.news));
      fs.renameSync(STATE + '.tmp', STATE);
      this.app.changed();
    } catch (e) {
      this.askedAt = Date.now() + 40 * MIN; // 一小时后再试,期间照旧显示上次的
      throw e;
    } finally { this.busy = false; }
  }

  /**
   * 这个号收到那次重置没有。重置以后每周额度会从那时候重新起算,所以看这一周是不是正好从宣布前后开始的;
   * 再看记录:额度有没有在到期之前就清零。
   * true 收到 | false 没收到 | null 看不出来(当时没用过、还没查到、正好碰上自己到期)
   */
  got(account, reset) {
    if (reset.banked) return null;
    const windows = this.app.quota.get(account.id).snapshot?.windows || [];
    const week = windows.filter((w) => w.id.startsWith('codex:') && w.periodMs > 24 * HOUR).sort((a, b) => b.periodMs - a.periodMs)[0];
    if (!week) return null;
    const fresh = (resetsAt, within) => resetsAt - week.periodMs >= reset.at - 15 * MIN && resetsAt - week.periodMs <= reset.at + within;
    if (fresh(week.resetsAt, 2 * HOUR)) return true;
    const rows = this.app.db.prepare('SELECT ts, used, resets_at FROM history WHERE account_id=? AND window_id=? AND ts BETWEEN ? AND ? ORDER BY ts')
      .all(account.id, week.id, reset.at - 5 * 24 * HOUR, reset.at + 30 * HOUR);
    // 他有时候按下去了才说,往前让一刻钟
    const before = rows.filter((r) => r.ts <= reset.at - 15 * MIN).at(-1);
    if (!before || before.used < 2 || !before.resets_at) return null;
    const after = rows.filter((r) => r.ts > before.ts && r.ts < before.resets_at - 10 * MIN);
    const drop = after.find((r) => r.used < before.used - 1);
    if (drop) return fresh(drop.resets_at, 30 * HOUR) || null; // 少了却不是重新起算的:换了账号之类,不下结论
    return after.some((r) => r.ts >= reset.at + 3 * HOUR) ? false : null;
  }

  view(account, now = Date.now()) {
    if (account.provider !== 'codex' || !account.enabled || !this.app.config.settings.codexResets) return null;
    const { last, next } = this.news;
    if (!last.length) return null;
    const results = last.filter((r) => !r.banked).map((r) => this.got(account, r));
    const { until, ...coming } = next || {};
    return {
      last: { ...last[0], got: this.got(account, last[0]) },
      next: next && now < until && !(last[0].at > next.at) ? coming : null,
      never: results.filter((r) => r === false).length >= 2 && !results.includes(true), // 前几次都没收到,多半不在范围里
    };
  }

  /** 托盘说一声:刚重置了、刚宣布要重置。收不到的号不打扰 */
  alerts(now = Date.now()) {
    const { config } = this.app;
    if (!config.settings.notify) return [];
    const mine = config.accounts.map((a) => this.view(a, now)).filter((v) => v && !v.never);
    if (!mine.length) return [];
    const { last, next } = mine[0];
    const list = [];
    if (now - last.at < 3 * HOUR) list.push({ key: `cx|${last.id}`, title: last.banked ? 'Codex 送了一次重置' : 'Codex 额度重置了', body: last.text });
    if (next && now - next.at < 12 * HOUR) list.push({ key: `cx|${next.id}`, title: 'Codex 预告要重置', body: next.text });
    return list;
  }
}
