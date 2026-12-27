// 反重力:只运行官方 `agy usage --json` 和 `agy login --status`(Google 条款不允许第三方直接使用它的登录令牌)
import fs from 'node:fs';
import path from 'node:path';
import { run, cleanEnv, findBinary } from '../exec.js';
import { HOME, PROBE_DIR } from '../store.js';
import { ProviderError, clampPct, num } from './common.js';

// 独立目录账号:把 HOME 指过去,并让 agy 把登录信息存成文件,这样不会和主账号互相顶掉
function isolatedEnv(dir) {
  return { USERPROFILE: dir, HOME: dir, AGY_CLI_FORCE_FILE_TOKEN_STORAGE: '1' };
}

/** agy 没给出额度时,它的话是什么意思 */
export function troubleOf(said, timedOut = false) {
  const text = said.replace(/https?:\/\/\S+/g, ''); // 网址里也有 signin 之类的字,不能拿来判断
  if (/verify your account/i.test(text)) {
    const link = /https:\/\/accounts\.google\.com\/[\w\-.~:/?#[\]@!$&'()*+,;=%]+/.exec(said)?.[0] || ''; // 只认 Google 自己的登录网站
    return Object.assign(new ProviderError('verify', '登录没掉,但 Google 要你先验证这个账号,验证完就能查了'), { link });
  }
  if (/not eligible/i.test(text)) return new ProviderError('unavailable', '这个 Google 账号现在用不了 Antigravity');
  if (/sign ?in|log ?in|unauthenticated|expired/i.test(text)) return new ProviderError('signed_out', '未登录或登录已过期');
  if (/429|quota exceeded|too many/i.test(text)) return new ProviderError('rate_limited', '查询被限流,稍后自动重试');
  return new ProviderError('unavailable', timedOut ? 'agy 响应超时(可能正在自动更新)' : (text.trim().split('\n')[0] || 'agy 没有返回数据').slice(0, 160));
}

export default {
  type: 'antigravity',
  name: 'Antigravity',
  login: true,
  fields: [{ key: 'configDir', label: '独立账号目录(主账号留空)', placeholder: '留空=当前 agy 登录的账号' }],
  defaultDir: () => path.join(HOME, '.gemini'),

  async query(account, ctx) {
    const bin = findBinary('agy', ctx.settings.binaries.agy);
    if (!bin) throw new ProviderError('not_installed', '没找到 agy 命令(请安装 Antigravity CLI)');
    const dir = account.fields?.configDir;
    if (dir) fs.mkdirSync(dir, { recursive: true });
    const env = cleanEnv(dir ? isolatedEnv(dir) : {});
    const args = dir ? ['--no-server', 'usage', '--json'] : ['usage', '--json'];
    const res = await run(bin, args, { env, cwd: PROBE_DIR, timeoutMs: 90000 });
    let out = null;
    const start = res.stdout.indexOf('{');
    if (start >= 0) { try { out = JSON.parse(res.stdout.slice(start)); } catch {} }
    const groups = out?.command?.data?.groups;
    if (!Array.isArray(groups)) throw troubleOf(`${res.stdout} ${res.stderr}`, res.timedOut);
    const windows = [];
    for (const group of groups) {
      const name = /claude|gpt/i.test(group.name) ? 'Claude/GPT' : /^gemini models$/i.test(group.name) ? 'Gemini' : group.name;
      for (const b of group.buckets || []) {
        const remaining = num(b.remaining_fraction);
        if (b.disabled || remaining === null) continue;
        const short = b.window === '5h';
        windows.push({
          id: b.id,
          label: `${name} · ${short ? '5 小时' : b.window === 'weekly' ? '本周' : b.window}`,
          usedPercent: clampPct((1 - remaining) * 100),
          resetsAt: b.reset_time ? Date.parse(b.reset_time) : null,
          periodMs: short ? 5 * 3600e3 : 7 * 86400e3,
          aux: name === 'Claude/GPT', // 附带额度:缩略显示和提醒不看它,展开账号才看
        });
      }
    }
    if (!windows.length) throw new ProviderError('unavailable', 'agy 返回里没有额度项');
    // 额度数据里没有账号,邮箱要从登录状态那句话里取(不提问、不花额度)
    const status = await run(bin, dir ? ['--no-server', 'login', '--status'] : ['login', '--status'], { env, cwd: PROBE_DIR, timeoutMs: 30000 });
    const email = /[\w.+-]+@[\w-]+(?:\.[\w-]+)+/.exec(status.stdout)?.[0] || '';
    return { plan: null, identity: email ? { key: `antigravity:${email}`, email } : null, windows, balances: [], notes: [] };
  },

  loginCommand(account, ctx) {
    const bin = findBinary('agy', ctx.settings.binaries.agy);
    if (!bin) throw new ProviderError('not_installed', '没找到 agy 命令');
    const dir = account.fields?.configDir;
    if (dir) fs.mkdirSync(dir, { recursive: true });
    return {
      title: `登录 ${account.label}`,
      bin,
      args: dir ? ['--no-server'] : [],
      env: dir ? isolatedEnv(dir) : {},
      tips: [`正在为「${account.label}」登录 Google 账号。`, '按界面提示登录,看到聊天界面就说明成功了,然后输入 /exit 退出。'],
    };
  },
};
