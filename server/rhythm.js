// 自动刷新的节奏:所有账号共用一个时间,到点一起查。
// 有哪家被限流,就全部一起放慢几分钟;之后连着几轮都顺利,再一点点缩回设置的间隔。重启也记得。
const MAX_MINUTES = 60;
const RECENT = 3 * 3600e3;
const CALM_ROUNDS = 3; // 连着顺利几轮才缩短一次
const SHRINK = 3; // 每次缩短几分钟

export class Rhythm {
  constructor(app, lastAt = 0) {
    this.app = app;
    app.db.prepare("DELETE FROM pace WHERE account_id<>'*'").run();
    const row = app.db.prepare("SELECT slow, calm FROM pace WHERE account_id='*'").get();
    this.extra = row?.slow || 0; // 比设置多等几分钟
    this.calm = row?.calm || 0;
    this.hit = false; // 这一轮里有没有谁被限流
    this.hits = []; // 最近几次限流的时间
    this.started = false;
    this.nextAt = lastAt ? lastAt + this.every * 60e3 : 0;
  }

  get base() { return Math.max(5, Number(this.app.config.settings.refreshEvery) || 15); }
  get every() { return Math.max(this.base, Math.min(this.base + this.extra, MAX_MINUTES)); }

  /** 到点了,开始新的一轮 */
  start(now = Date.now()) {
    if (this.started && !this.hit && this.extra > 0 && ++this.calm >= CALM_ROUNDS) {
      this.extra = Math.max(0, this.extra - SHRINK);
      this.calm = 0;
    }
    this.started = true;
    this.hit = false;
    this.restart(now);
  }

  /** 刚手动全部刷新过,或者改了设置:从现在重新计时 */
  restart(now = Date.now()) {
    this.nextAt = now + this.every * 60e3;
    this.#save();
  }

  /** 有账号被限流。一轮里不管几家、被拒几次,只放慢一次,加 5 分钟;三小时内第三次起加 10 分钟。
   *  接口要求等多久只管被限流的那个号(它自己的补查时间),不拖累别家 */
  limited(now = Date.now()) {
    if (this.hit) return;
    this.hit = true;
    this.calm = 0;
    this.hits = [...this.hits.filter((t) => now - t < RECENT), now];
    const step = this.hits.length > 2 ? 10 : 5;
    const before = this.every;
    this.extra = Math.max(0, Math.min(this.extra + step, MAX_MINUTES - this.base));
    this.nextAt += (this.every - before) * 60e3;
    this.#save();
  }

  /** 先前当成限流的,其实是登录失效:白放慢的还回来 */
  forgive(now = Date.now()) {
    Object.assign(this, { extra: 0, calm: 0, hit: false, hits: [] });
    this.nextAt = Math.min(this.nextAt, now + this.every * 60e3);
    this.#save();
  }

  view() { return { base: this.base, every: this.every, nextAt: this.nextAt }; }

  #save() {
    this.app.db.prepare("INSERT INTO pace VALUES('*',?,?) ON CONFLICT(account_id) DO UPDATE SET slow=excluded.slow, calm=excluded.calm").run(this.extra, this.calm);
  }
}
