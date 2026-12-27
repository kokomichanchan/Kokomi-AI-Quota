// 各平台共用的小工具
import crypto from 'node:crypto';

export class ProviderError extends Error {
  /** code: signed_out | verify(登着,但平台要本人去验证账号,link 是验证页)| rate_limited | not_installed | bad_key | no_key | unavailable */
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

export const clampPct = (v) => Math.round(Math.max(0, Math.min(100, v)) * 10) / 10;
export const num = (v) => {
  const n = typeof v === 'string' && v.trim() !== '' ? Number(v) : v;
  return typeof n === 'number' && Number.isFinite(n) ? n : null;
};
export const shortHash = (s) => crypto.createHash('sha256').update(String(s)).digest('hex').slice(0, 12);

/** 截图用:邮箱和 Key 尾号整个打码 */
export const maskId = (text) => (!text ? '' : text.startsWith('Key ') ? 'Key ••••' : '••••••');

export async function httpJson(url, { headers = {}, timeoutMs = 15000 } = {}) {
  let res;
  try {
    res = await fetch(url, { headers: { Accept: 'application/json', ...headers }, signal: AbortSignal.timeout(timeoutMs) });
  } catch (e) {
    throw new ProviderError('unavailable', `网络请求失败:${e.cause?.code || e.name}`);
  }
  const text = await res.text();
  let json = null;
  try { json = JSON.parse(text); } catch {}
  return { status: res.status, json, text, waitSeconds: Number(res.headers.get('retry-after')) || 0 };
}

export function checkHttp({ status, json, waitSeconds }) {
  if (status === 401 || status === 403) throw new ProviderError('bad_key', `API Key 无效或没有权限(HTTP ${status})`);
  if (status === 429) throw Object.assign(new ProviderError('rate_limited', '接口限流(HTTP 429),稍后自动重试'), { waitSeconds });
  if (status < 200 || status >= 300) throw new ProviderError('unavailable', `接口返回 HTTP ${status}`);
  if (!json) throw new ProviderError('unavailable', '接口返回的不是 JSON');
  return json;
}
