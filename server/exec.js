// 找官方命令行工具、运行它们、打开登录终端
import fs from 'node:fs';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { HOME, DATA_DIR } from './store.js';

const LOCAL = process.env.LOCALAPPDATA || path.join(HOME, 'AppData', 'Local');
const ROAMING = process.env.APPDATA || path.join(HOME, 'AppData', 'Roaming');

/** 子进程环境:去掉 CLAUDE* / ANTHROPIC*,避免继承外层会话或中转地址 */
export function cleanEnv(extra = {}) {
  const env = {};
  for (const [k, v] of Object.entries(process.env)) {
    // PSModulePath:从新版 PowerShell 里启动时带着它的模块路径,Windows 自带的 PowerShell 会因此连基本命令都找不到
    if (/^(CLAUDE|ANTHROPIC|PSModulePath$)/i.test(k)) continue;
    env[k] = v;
  }
  return { ...env, ...extra };
}

function exists(p) {
  try { return fs.statSync(p).isFile(); } catch { return false; }
}

function fromPath(name) {
  const dirs = (process.env.PATH || '').split(path.delimiter).filter(Boolean);
  for (const ext of ['.exe', '.cmd', '.bat']) {
    for (const d of dirs) {
      const p = path.join(d, name + ext);
      if (exists(p)) return p;
    }
  }
  return null;
}

function newestCodexBundled() {
  const root = path.join(LOCAL, 'OpenAI', 'Codex', 'bin');
  try {
    return fs.readdirSync(root)
      .map((d) => path.join(root, d, 'codex.exe'))
      .filter(exists)
      .sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs)[0] || null;
  } catch { return null; }
}

export function findBinary(name, override) {
  if (override && exists(override)) return override;
  const fallbacks = {
    claude: [path.join(HOME, '.local', 'bin', 'claude.exe'), path.join(ROAMING, 'npm', 'claude.cmd')],
    codex: [path.join(ROAMING, 'npm', 'codex.cmd')],
    agy: [path.join(LOCAL, 'agy', 'bin', 'agy.exe')],
  };
  if (name === 'codex') {
    const bundled = newestCodexBundled();
    if (bundled) return bundled;
  }
  return fromPath(name) || (fallbacks[name] || []).find(exists) || null;
}

const quote = (s) => (/[\s"&|<>^()]/.test(s) ? `"${String(s).replace(/"/g, '""')}"` : String(s));

export function spawnTool(bin, args, opts = {}) {
  if (/\.(cmd|bat)$/i.test(bin)) {
    const line = [bin, ...args].map(quote).join(' ');
    return spawn(process.env.ComSpec || 'cmd.exe', ['/d', '/s', '/c', `"${line}"`], {
      ...opts, windowsHide: true, windowsVerbatimArguments: true,
    });
  }
  return spawn(bin, args, { ...opts, windowsHide: true });
}

export function killTree(child) {
  if (!child || child.exitCode !== null) return;
  if (process.platform === 'win32') spawnSync('taskkill', ['/pid', String(child.pid), '/T', '/F'], { windowsHide: true });
  else child.kill('SIGKILL');
}

export function run(bin, args, { env, cwd, timeoutMs = 60000 } = {}) {
  return new Promise((resolve) => {
    let stdout = '';
    let stderr = '';
    let timedOut = false;
    let child;
    try {
      child = spawnTool(bin, args, { env, cwd, stdio: ['ignore', 'pipe', 'pipe'] });
    } catch (e) {
      resolve({ code: -1, stdout, stderr: String(e), timedOut });
      return;
    }
    const timer = setTimeout(() => { timedOut = true; killTree(child); }, timeoutMs);
    child.stdout.setEncoding('utf8').on('data', (d) => { stdout += d; });
    child.stderr.setEncoding('utf8').on('data', (d) => { stderr += d; });
    const done = (code) => { clearTimeout(timer); resolve({ code, stdout, stderr, timedOut }); };
    child.on('error', (e) => { stderr += String(e); done(-1); });
    child.on('close', done);
  });
}

// 单引号字符串转义(PowerShell 把弯引号也当引号)
const ps = (s) => `'${String(s).replace(/['\u2018\u2019\u201a\u201b]/g, '$&$&')}'`;

// 用 .ps1 而不是 .cmd:批处理在 UTF-8 代码页下解析中文会错位
export function writeLoginScript({ id, title, bin, args = [], env = {}, tips = [] }) {
  const file = path.join(DATA_DIR, `login-${id.replace(/[^\w-]/g, '')}.ps1`);
  const lines = [
    `$Host.UI.RawUI.WindowTitle = ${ps(title)}`,
    "Get-ChildItem env: | Where-Object { $_.Name -match '^(CLAUDE|ANTHROPIC)' } | ForEach-Object { Remove-Item -LiteralPath \"env:$($_.Name)\" -ErrorAction SilentlyContinue }",
    ...Object.entries(env).map(([k, v]) => `$env:${k} = ${ps(v)}`),
    "Write-Host ''",
    ...tips.map((t) => `Write-Host ${ps('  ' + t)}`),
    "Write-Host ''",
    `& ${ps(bin)} ${args.map(ps).join(' ')}`,
    "Write-Host ''",
    `Read-Host ${ps('  完成后按回车关闭这个窗口,回到额度表点「刷新」')} | Out-Null`,
  ];
  fs.writeFileSync(file, '\ufeff' + lines.join('\r\n') + '\r\n', 'utf8');
  return file;
}

/** 打开一个可见的终端窗口跑登录命令(登录必须由用户本人完成) */
export function openLoginTerminal(command) {
  const file = writeLoginScript(command);
  spawn(process.env.ComSpec || 'cmd.exe', ['/d', '/s', '/c', `"start "" powershell -NoProfile -ExecutionPolicy Bypass -File "${file}""`], {
    detached: true, stdio: 'ignore', windowsVerbatimArguments: true, env: { ...process.env, PSModulePath: undefined },
  }).unref();
}

export function openAppWindow(url) {
  const candidates = [
    process.env['ProgramFiles(x86)'] && path.join(process.env['ProgramFiles(x86)'], 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
    process.env.ProgramFiles && path.join(process.env.ProgramFiles, 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
    process.env.ProgramFiles && path.join(process.env.ProgramFiles, 'Google', 'Chrome', 'Application', 'chrome.exe'),
  ].filter(Boolean);
  const browser = candidates.find(exists);
  if (browser) {
    spawn(browser, [`--app=${url}`, '--window-size=1200,860'], { detached: true, stdio: 'ignore' }).unref();
  } else {
    spawn(process.env.ComSpec || 'cmd.exe', ['/d', '/c', 'start', '', url], { detached: true, stdio: 'ignore' }).unref();
  }
}
