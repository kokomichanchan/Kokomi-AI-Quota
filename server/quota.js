// 额度刷新调度:缓存最后一次成功数据、失败退避、历史记录、用完时间预测
import { billDays, billDayOf, billPart, forgetBill, wholeDay } from './bill.js';
import { inOrder } from '../web/format.js';
import { byType } from './providers/index.js';
import { maskId } from './providers/common.js';
import { webOpen } from './providers/takomaweb.js';
import { Rhythm } from './rhythm.js';
import { accountUsage } from './stats.js';

const MIN_MANUAL_GAP = 20e3;
const LOGGED = ['claude', 'codex', 'antigravity', 'gemini']; // 本机有逐条 token 记录的平台(source 同名)
const FLOP_MS = 10e3; // 悬浮窗 4 秒问一次,十秒内一定看得到;看到后它自己再显示十秒

const dayOf = (ts) => { const d = new Date(ts); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };

/** 账号页上那一行的状态。窗口已经关了、还没读完时是空的(页面写“正在读取”) */
const webView = (a, web) => (!a.web ? { on: false, state: '' } : webOpen(a.id) ? { on: true, state: 'open' }
  : { on: true, state: !web || web.state === 'open' ? '' : web.state, why: web?.why || '', again: !!web?.again });

export class QuotaManager {
  constructor(app) {
    this.app = app;
    this.state = new Map();
    this.chains = new Map(); // 同一平台串行查询
    for (const row of app.db.prepare('SELECT account_id, data, fetched_at FROM snapshots').all()) {
      try { this.state.set(row.account_id, { snapshot: JSON.parse(row.data), fetchedAt: row.fetched_at }); } catch {}
    }
    this.rhythm = new Rhythm(app, Math.max(0, ...[...this.state.values()].map((s) => s.fetchedAt)));
    // 被限流后的冷却要跨重启记住,否则每重启一次就又去问一次
    for (const row of app.db.prepare('SELECT * FROM holds WHERE until>?').all(Date.now())) {
      Object.assign(this.get(row.account_id), { nextAt: row.until, failures: row.failures, error: { code: 'rate_limited', message: row.message, at: Date.now() } });
    }
  }

  get(id) {
    let s = this.state.get(id);
    if (!s) this.state.set(id, (s = {}));
    return s;
  }

  forget(id) {
    this.state.delete(id);
    this.app.db.prepare('DELETE FROM snapshots WHERE account_id=?').run(id);
    this.app.db.prepare('DELETE FROM history WHERE account_id=?').run(id);
    this.app.db.prepare('DELETE FROM spent WHERE account_id=?').run(id);
    forgetBill(this.app.db, id);
    this.app.db.prepare('DELETE FROM holds WHERE account_id=?').run(id);
  }

  /** 用户关掉了某个可选项:它带来的那一条额度连同走势一起去掉,别的照旧 */
  dropWindow(id, windowId) {
    const snap = this.get(id).snapshot;
    if (snap) {
      snap.windows = snap.windows.filter((w) => w.id !== windowId);
      delete snap.web;
      this.app.db.prepare('UPDATE snapshots SET data=? WHERE account_id=?').run(JSON.stringify(snap), id);
    }
    this.app.db.prepare('DELETE FROM history WHERE account_id=? AND window_id=?').run(id, windowId);
  }

  /** 账号配置变了:旧错误和旧数据作废 */
  reset(id) {
    this.forget(id);
  }

  /** 正被限流:批量刷新要跳过它,再问只会让等待时间翻倍 */
  held(id) {
    const s = this.get(id);
    return s.error?.code === 'rate_limited' && s.nextAt > Date.now();
  }

  /** 全部刷新时跳过了一个正被限流的账号:也要说一声,免得以为已经刷新了 */
  skip(id) {
    const s = this.get(id);
    const minutes = Math.max(1, Math.ceil((s.nextAt - Date.now()) / 60e3));
    s.flop = { at: Date.now(), text: '限流中', detail: `还在限流,这次没有去查,约 ${minutes} 分钟后自动重试` };
  }

  refresh(id, { manual = false } = {}) {
    const account = this.app.config.accounts.find((a) => a.id === id);
    const provider = account && byType[account.provider];
    if (!provider) return Promise.resolve();
    const s = this.get(id);
    if (manual && !s.pending && s.lastAttempt && Date.now() - s.lastAttempt < MIN_MANUAL_GAP && !s.error) return Promise.resolve();
    if (manual) Object.assign(s, { asked: true, flop: null });
    if (s.pending) return s.pending;
    s.loading = true;
    const chain = this.chains.get(provider.type) || Promise.resolve();
    s.pending = chain.then(() => this.#query(account, provider, s, manual)).finally(() => {
      s.loading = false;
      s.pending = null;
      s.asked = false;
      this.app.changed?.();
    });
    this.chains.set(provider.type, s.pending.catch(() => {}));
    return s.pending;
  }

  async #query(account, provider, s, manual) {
    s.lastAttempt = Date.now();
    const ctx = {
      settings: this.app.config.settings,
      previous: s.snapshot || null,
      freshByIdentity: (key) => {
        if (manual) return null;
        for (const [otherId, o] of this.state) {
          if (otherId !== account.id && !o.error && o.snapshot?.identity?.key === key && Date.now() - o.fetchedAt < 4 * 60e3) {
            const { windows, balances, notes } = o.snapshot;
            return { windows, balances, notes };
          }
        }
        return null;
      },
    };
    try {
      const snapshot = await provider.query(account, ctx);
      if (!this.app.config.accounts.includes(account)) return; // 查询途中被删了
      const now = Date.now();
      Object.assign(s, { snapshot, fetchedAt: now, error: null, failures: 0, nextAt: null });
      this.app.db.prepare('DELETE FROM holds WHERE account_id=?').run(account.id);
      this.app.db.prepare('INSERT INTO snapshots VALUES(?,?,?) ON CONFLICT(account_id) DO UPDATE SET data=excluded.data, fetched_at=excluded.fetched_at')
        .run(account.id, JSON.stringify(snapshot), now);
      this.#record(account.id, snapshot, now);
      if (snapshot.web?.again) setTimeout(() => account.web && this.refresh(account.id), snapshot.web.again).unref();
    } catch (e) {
      s.failures = (s.failures || 0) + 1;
      const code = e.code && typeof e.code === 'string' && /^[a-z_]+$/.test(e.code) ? e.code : 'unavailable';
      s.error = { code, message: e.message, at: Date.now(), ...e.link && { link: e.link } };
      if (s.asked) s.flop = { at: Date.now(), text: code === 'rate_limited' ? '限流中' : '刷新失败', detail: e.message };
      const now = Date.now();
      if (code === 'signed_out') {
        const holds = this.app.db.prepare('SELECT account_id id FROM holds').all();
        if (holds.length && holds.every((h) => h.id === account.id)) this.rhythm.forgive(now);
      }
      if (code === 'rate_limited') {
        this.rhythm.limited(now);
        // 接口说了要等多久:到时间单独补查一次。又被拒,或者没说要等多久,就等下一轮大家一起查
        const told = e.waitSeconds ? now + (Math.min(e.waitSeconds, 3600) + 30) * 1000 : 0;
        s.nextAt = told && s.failures === 1 ? told : Math.max(told, this.rhythm.nextAt, now + 60e3);
      } else if (['signed_out', 'verify', 'not_installed', 'bad_key', 'no_key'].includes(code)) s.nextAt = Math.max(this.rhythm.nextAt, now + 60e3);
      else s.nextAt = now + Math.min(1.5 * 2 ** (s.failures - 1), 30) * 60e3;
      if (e.retryAfter) s.nextAt = Math.max(s.nextAt, now + e.retryAfter * 60e3);
      if (code === 'rate_limited') {
        this.app.db.prepare('INSERT INTO holds VALUES(?,?,?,?) ON CONFLICT(account_id) DO UPDATE SET until=excluded.until, failures=excluded.failures, message=excluded.message')
          .run(account.id, s.nextAt, s.failures, e.message);
      } else this.app.db.prepare('DELETE FROM holds WHERE account_id=?').run(account.id);
      // 登录失效时不要继续展示旧账号的数字
      if (code === 'signed_out' || code === 'no_key') {
        s.snapshot = null;
        this.app.db.prepare('DELETE FROM snapshots WHERE account_id=?').run(account.id);
      }
    }
  }

  #record(accountId, snapshot, now) {
    const last = this.app.db.prepare('SELECT used, ts FROM history WHERE account_id=? AND window_id=? ORDER BY ts DESC LIMIT 1');
    const insert = this.app.db.prepare('INSERT INTO history VALUES(?,?,?,?,?)');
    for (const w of snapshot.windows || []) {
      const prev = last.get(accountId, w.id);
      if (!prev || prev.used !== w.usedPercent || now - prev.ts > 20 * 60e3) insert.run(accountId, w.id, now, w.usedPercent, w.resetsAt || null);
    }
    for (const b of snapshot.balances || []) {
      if (!b.track || !Number.isFinite(b.amount)) continue;
      const prev = last.get(accountId, `balance:${b.id}`);
      // 总消费:官网的累计数当起点,之后余额少多少就加多少。刚填完的那一次不加,官网的数里已经有了
      this.app.db.prepare('UPDATE spent SET total = total + CASE WHEN fresh THEN 0 ELSE ? END, fresh = 0 WHERE account_id=? AND balance_id=?')
        .run(prev ? Math.max(0, prev.used - b.amount) : 0, accountId, b.id);
      if (!prev || prev.used !== b.amount || now - prev.ts > 20 * 60e3) insert.run(accountId, `balance:${b.id}`, now, b.amount, null);
    }
    this.app.db.prepare('DELETE FROM history WHERE ts < ?').run(now - 120 * 86400e3);
  }

  /** 到点就全部一起查;上次没查成的,到它自己的时间补查 */
  tick(now = Date.now()) {
    const due = now >= this.rhythm.nextAt;
    if (due) this.rhythm.start(now);
    for (const a of this.app.config.accounts) {
      if (!a.enabled) continue;
      const s = this.get(a.id);
      if (s.pending || (s.error && s.nextAt > now)) continue;
      // 刚启用的账号,或者关机很久后刚打开:不等下一轮
      const old = !s.fetchedAt || now - s.fetchedAt > (this.rhythm.every + 2) * 60e3;
      if (due || s.error || old) this.refresh(a.id);
    }
  }

  /** 用户照官网填的累计消费;填空就是不要了 */
  setSpent(accountId, amount) {
    const b = this.get(accountId).snapshot?.balances?.find((x) => x.track);
    if (!b) return;
    this.app.db.prepare('DELETE FROM spent WHERE account_id=?').run(accountId);
    if (amount !== null) this.app.db.prepare('INSERT INTO spent VALUES(?,?,?,1)').run(accountId, b.id, amount);
  }

  /** 余额花了多少,按自然日算(近 7 天 = 今天和前 6 天)。只加每次减少的部分,充值不算。记录不满一天不推算还能用几天 */
  #spend(accountId, b, now = Date.now()) {
    const book = this.#ledger(accountId, b, now);
    if (!book) return null;
    const from = (days) => new Date(now).setHours(0, 0, 0, 0) - days * 86400e3;
    const since = (days) => [...book.days].reduce((sum, [day, cost]) => (day >= dayOf(from(days) + 3600e3) ? sum + cost : sum), 0);
    const month = `${dayOf(now).slice(0, 7)}-01`;
    const days = Math.min(7, Math.max(0, (now - book.start) / 86400e3));
    const week = since(6);
    return {
      // full…:这一段从头到尾都有记录,数字才算准
      since: book.start, today: since(0), week, month: since(29), thisMonth: [...book.days].reduce((sum, [day, cost]) => (day >= month ? sum + cost : sum), 0),
      fullDay: book.start <= from(0), fullWeek: book.start <= from(6), fullMonth: book.start <= from(29), fullThisMonth: book.start <= new Date(now).setHours(0, 0, 0, 0) - (new Date(now).getDate() - 1) * 86400e3,
      days: Math.round(days * 10) / 10, // 取一位小数:每次都变的话,网页会不停重画
      total: this.app.db.prepare('SELECT total FROM spent WHERE account_id=? AND balance_id=?').get(accountId, b.id)?.total ?? null,
      daysLeft: days >= 1 && week > 0 && b.amount > 0 ? Math.floor(b.amount / (week / days)) : null,
    };
  }

  /**
   * 近 30 天每天花了多少:余额少了多少就是花了多少;导入过官网账单的,账单盖到的那些天用账单。
   * start:从哪一刻起是连着的、没有漏的。known(天):这一天有没有记录
   */
  #ledger(accountId, b, now = Date.now()) {
    const id = `balance:${b.id}`;
    const rows = this.app.db.prepare(`SELECT ts, used FROM history WHERE account_id=? AND window_id=?
      AND ts >= coalesce((SELECT max(ts) FROM history WHERE account_id=? AND window_id=? AND ts<?), 0) ORDER BY ts`)
      .all(accountId, id, accountId, id, now - 31 * 86400e3);
    const bill = billDays(this.app.db, accountId, b.currency);
    if (!rows.length && !bill) return null;
    const midnight = (day) => new Date(`${day}T00:00`).getTime();
    const days = new Map();
    const billed = new Map();
    for (const [day, until] of bill?.until || []) {
      // 下载那天账单只有前半截:余额从零点就记着的话,那天全听余额的,否则两边接起来
      if (!wholeDay(day, until) && rows[0]?.ts <= Date.parse(day)) continue;
      billed.set(day, until);
      days.set(day, bill.cost.get(day) || 0);
    }
    for (let i = 1; i < rows.length; i++) {
      if (billed.get(billDayOf(rows[i].ts)) >= rows[i].ts) continue; // 账单里已经有了
      const day = dayOf(rows[i].ts);
      days.set(day, (days.get(day) || 0) + Math.max(0, rows[i - 1].used - rows[i].used));
    }
    // 从最早一次余额往前,账单能接上多少天就算到哪天
    let start = rows[0]?.ts ?? Math.max(...bill.until.values());
    for (;;) {
      const day = dayOf(start - 1);
      const until = bill?.until.get(day);
      if (!until || (until < start && !wholeDay(day, until))) break;
      start = midnight(day);
    }
    return { days, start, known: (day) => day >= dayOf(start) || !!bill?.until.has(day) };
  }

  /** 按最近几小时的消耗速度推算,若会在重置前用完则返回时间 */
  #forecast(accountId, w) {
    if (!w.resetsAt || w.usedPercent >= 100 || w.usedPercent <= 0) return null;
    const now = Date.now();
    const long = w.periodMs > 86400e3;
    const span = long ? 24 * 3600e3 : 3600e3;
    const rows = this.app.db.prepare('SELECT ts, used, resets_at FROM history WHERE account_id=? AND window_id=? AND ts>=? ORDER BY ts')
      .all(accountId, w.id, now - span)
      .filter((r) => r.resets_at && Math.abs(r.resets_at - w.resetsAt) < 30 * 60e3);
    if (rows.length < 2) return null;
    const dt = now - rows[0].ts;
    const du = w.usedPercent - rows[0].used;
    // 周额度要看够半天再外推:拿一小段猛用的时间推一整周,会报出离谱的“今天就用完”
    if (dt < (long ? 6 * 3600e3 : 15 * 60e3) || du <= 0) return null;
    const eta = now + ((100 - w.usedPercent) / du) * dt;
    return eta < w.resetsAt ? Math.round(eta) : null;
  }

  view() {
    const seen = new Map();
    // 反重力和 Gemini App 是同一份 Google 会员,agy 又不给档位:邮箱相同就沿用 Gemini App 查到的
    const mailOf = (snap) => snap?.identity?.email?.toLowerCase();
    const googleTiers = new Map(this.app.config.accounts.filter((a) => a.provider === 'gemini')
      .map((a) => this.get(a.id).snapshot).filter((snap) => snap?.plan && mailOf(snap)).map((snap) => [mailOf(snap), snap]));
    return this.app.config.accounts.map((a) => {
      const s = this.get(a.id);
      const provider = byType[a.provider];
      const snap = s.snapshot;
      const tier = snap?.plan ? snap : a.provider === 'antigravity' ? googleTiers.get(mailOf(snap)) : null;
      let duplicateOf = null;
      const key = a.enabled ? snap?.identity?.key : null;
      if (key) {
        if (seen.has(key)) duplicateOf = seen.get(key);
        else seen.set(key, a.label);
      }
      const shown = { ...a.fields };
      provider?.tidy?.(shown); // 早先存的账号没记登录方式,编辑时要认得出来
      return {
        id: a.id,
        provider: a.provider,
        logo: provider?.logoOf?.(a.fields) || a.provider, // 同一类账号里有自己 logo 的中转站(Takoma)
        providerName: provider?.name || a.provider,
        label: a.label,
        enabled: a.enabled,
        activity: this.app.activity?.of(a.id) || null, // 这台电脑上有几个会话在干活、在等人
        canLogin: !!provider?.login,
        web: provider?.web?.(a) ? webView(a, snap?.web) : null, // 可选的网页登录(Takoma)
        keyHints: Object.fromEntries((provider?.fields || []).filter((f) => f.secret && a.fields?.[f.key]).map((f) => [f.key, provider.keyHint?.(a.fields[f.key]) || `…${a.fields[f.key].slice(-4)}`])),
        fields: Object.fromEntries((provider?.fields || []).map((f) => [f.key, f.secret && a.fields?.[f.key] ? '••••••' : shown[f.key] || ''])),
        billPage: provider?.billPage || '',
        plan: tier?.plan || null,
        scale: tier?.scale || null, // 同名档位的倍率:Claude Max 5x、ChatGPT Pro 200、Google Ultra 20x
        boost: snap?.boost && snap.boost.from <= Date.now() && Date.now() < snap.boost.to ? snap.boost : null, // 官方限时加倍:{ times, from, to }
        resets: this.app.resets?.view(a) || null, // Codex 的临时重置
        email: (this.app.config.settings.maskEmail ? maskId(snap?.identity?.email) : snap?.identity?.email) || null,
        windows: inOrder(snap?.windows || []).map((w) => ({ ...w, exhaustAt: this.#forecast(a.id, w) })),
        balances: (snap?.balances || []).map((b) => (b.track ? { ...b, spend: this.#spend(a.id, b) } : b)),
        notes: snap?.notes || [],
        official: snap?.official || null,
        fetchedAt: snap ? s.fetchedAt : null,
        error: s.error || null,
        loading: !!s.loading,
        flop: s.flop && Date.now() - s.flop.at < FLOP_MS ? s.flop : null, // 手动刷新没成功
        nextAt: s.error ? s.nextAt : this.rhythm.nextAt,
        duplicateOf,
      };
    });
  }

  /**
   * 主页面卡片上的细节:本机消耗和额度走势。
   * 日志里没写是哪个账号发的请求,同一家有几个账号时分不开,只能给合计(shared)
   */
  details() {
    const enabled = this.app.config.accounts.filter((a) => a.enabled);
    const since = Date.now() - 7 * 86400e3;
    return Object.fromEntries(enabled.map((a) => {
      const usage = LOGGED.includes(a.provider) ? accountUsage(this.app.db, { source: a.provider }) : null;
      const purse = this.get(a.id).snapshot?.balances?.find((b) => b.track);
      const trend = inOrder(this.get(a.id).snapshot?.windows || []).map((w) => ({ id: w.id, points: this.#trend(a.id, w.id, since) })).filter((t) => t.points.length > 1);
      return [a.id, { usage: usage?.month.total ? usage : null, shared: enabled.filter((o) => o.provider === a.provider).length > 1, trend, spent: purse ? this.#spentDaily(a.id, purse) : null, bill: purse ? billPart(this.app.db, a.id, purse.currency) : null, billNote: this.app.bills?.noteOf(a.id) || '' }];
    }));
  }

  /** 主页面那排柱子。没有记录的那些天是 null */
  #spentDaily(accountId, b, now = Date.now()) {
    const book = this.#ledger(accountId, b, now);
    return book && Array.from({ length: 30 }, (_, i) => {
      const at = new Date(now);
      at.setDate(at.getDate() - 29 + i);
      const day = dayOf(at);
      return { day, spent: book.known(day) ? book.days.get(day) || 0 : null };
    });
  }

  /** 一项额度最近几天的已用百分比 [[时间, 已用]…];一直没变的那一段只留头尾 */
  #trend(accountId, windowId, since) {
    const rows = this.app.db.prepare('SELECT ts, used FROM history WHERE account_id=? AND window_id=? AND ts>=? ORDER BY ts').all(accountId, windowId, since);
    return rows.filter((r, i) => !i || i === rows.length - 1 || r.used !== rows[i - 1].used || r.used !== rows[i + 1].used).map((r) => [r.ts, r.used]);
  }

  history(accountId, days = 7) {
    return this.app.db.prepare('SELECT window_id, ts, used FROM history WHERE account_id=? AND ts>=? ORDER BY ts')
      .all(accountId, Date.now() - days * 86400e3);
  }
}
