// 账号的增删改
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { ACCOUNTS_DIR, saveConfig } from './store.js';
import { byType } from './providers/index.js';

const newId = (type) => `${type}-${crypto.randomBytes(3).toString('hex')}`;

export function cleanFields(provider, fields = {}, previous = {}) {
  const out = {};
  for (const f of provider.fields) {
    let v = fields[f.key] ?? previous[f.key] ?? '';
    v = String(v).trim();
    if (f.secret && v === '••••••') v = previous[f.key] || '';
    if (v) out[f.key] = v;
    else if (f.options) out[f.key] = f.options[0];
    if (f.tabs && !f.tabs.some((t) => t.id === out[f.key])) delete out[f.key];
  }
  provider.tidy?.(out);
  return out;
}

export function addAccount(config, { provider: type, label, fields = {}, useDefault = false }) {
  const provider = byType[type];
  if (!provider) throw new Error('未知的平台');
  const id = newId(type);
  const clean = cleanFields(provider, fields);
  if (provider.login && !useDefault && !clean.configDir) {
    clean.configDir = path.join(ACCOUNTS_DIR, id);
    fs.mkdirSync(clean.configDir, { recursive: true });
  }
  if (useDefault) delete clean.configDir;
  const nameOf = (f) => provider.nameOf?.(f) || provider.name;
  const base = nameOf(clean);
  const count = config.accounts.filter((a) => a.provider === type && nameOf(a.fields) === base).length;
  const account = { id, provider: type, label: String(label || '').trim() || `${base}${count ? ' ' + (count + 1) : ''}`, enabled: true, fields: clean };
  config.accounts.push(account);
  saveConfig(config);
  return account;
}

export function updateAccount(config, id, patch) {
  const i = config.accounts.findIndex((a) => a.id === id);
  if (i < 0) throw new Error('账号不存在');
  const account = config.accounts[i];
  let changed = false;
  if (typeof patch.label === 'string' && patch.label.trim()) account.label = patch.label.trim();
  if (typeof patch.enabled === 'boolean') account.enabled = patch.enabled;
  if (patch.fields) {
    const next = cleanFields(byType[account.provider], patch.fields, account.fields);
    changed = JSON.stringify(next) !== JSON.stringify(account.fields);
    account.fields = next;
  }
  if (patch.move === 'up' || patch.move === 'down') {
    const j = patch.move === 'up' ? i - 1 : i + 1;
    if (j >= 0 && j < config.accounts.length) [config.accounts[i], config.accounts[j]] = [config.accounts[j], config.accounts[i]];
  }
  // 拖到另一个账号上:占它的位置
  if (typeof patch.moveTo === 'string') {
    const j = config.accounts.findIndex((a) => a.id === patch.moveTo);
    if (j >= 0 && j !== i) config.accounts.splice(j, 0, ...config.accounts.splice(i, 1));
  }
  saveConfig(config);
  return { account, changed };
}

export function removeAccount(config, id) {
  const i = config.accounts.findIndex((a) => a.id === id);
  if (i < 0) return;
  const [account] = config.accounts.splice(i, 1);
  saveConfig(config);
  // 只删本工具自己创建的账号目录(里面是这个账号的登录信息),用户自己的目录绝不动
  const dir = account.fields?.configDir || (account.web && path.join(ACCOUNTS_DIR, account.id));
  if (dir && path.resolve(dir) === path.join(ACCOUNTS_DIR, account.id)) {
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch {}
  }
}
