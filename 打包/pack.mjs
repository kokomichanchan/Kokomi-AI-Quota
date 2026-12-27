// 打包:node 打包/pack.mjs [输出文件夹]
// 做出两个文件:安装包(自带运行环境)和更新包(只有程序本身,给自动更新用),再写一份带校验码的发布说明草稿。
// 只装下面 SHIP 里列的东西,装之前逐个文件查有没有个人信息,查到就停。
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import zlib from 'node:zlib';
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { cleanEnv } from '../server/exec.js';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.dirname(HERE);
const OUT = path.resolve(process.argv[2] || path.join(ROOT, '发布'));
const TEMP = fs.mkdtempSync(path.join(os.tmpdir(), 'aiq-pack-'));
const VERSION = fs.readFileSync(path.join(ROOT, 'version.txt'), 'utf8').trim();
const NEEDS_NODE = '22.15.0';
const SHIP = ['server', 'web', 'version.txt', 'docs/使用说明.md', 'LICENSE', '第三方许可.txt'];
const LAUNCHER = '扣扣米AI额度表.exe';
const CSC = path.join(process.env.SystemRoot, 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe');
if (!/^\d+\.\d{2}$/.test(VERSION)) throw new Error('version.txt 要写成 1.00 这样两位小数');

// 这一版改了什么,写在 docs/更新内容.md 里「## 版本号」下面
const changes = (fs.readFileSync(path.join(ROOT, 'docs', '更新内容.md'), 'utf8').replace(/\r/g, '').split(/^## /m).find((s) => s.startsWith(`${VERSION}\n`)) || '').slice(VERSION.length).trim();
if (!changes) throw new Error(`docs/更新内容.md 里还没写 ${VERSION} 改了什么`);

// ---------- 收集 ----------
const files = []; // [包里的路径, 内容]
const collect = (rel) => {
  const full = path.join(ROOT, rel);
  if (fs.statSync(full).isDirectory()) for (const name of fs.readdirSync(full).sort()) collect(`${rel}/${name}`);
  else files.push([rel, fs.readFileSync(full)]);
};
SHIP.forEach(collect);

// ---------- 查个人信息 ----------
const config = (() => { try { return JSON.parse(fs.readFileSync(path.join(os.homedir(), '.ai-quota', 'config.json'), 'utf8')); } catch { return {}; } })();
const secrets = (config.accounts || []).flatMap((a) => Object.entries(a.fields || {}).filter(([k, v]) => !['region', 'mode', 'site', 'kind', 'way', 'envKey'].includes(k) && String(v).length >= 10).map(([, v]) => String(v)));
const own = [os.userInfo().username, os.hostname(), ...secrets].filter((s) => s.length >= 4);
const SHAPES = [
  [/[\w.+-]+@(?:gmail|qq|163|126|outlook|hotmail|icloud|foxmail)\.\w+/i, '邮箱'], [/\b(?:sk|pst|sess)-[A-Za-z0-9_-]{16,}/, '密钥'], [/\bgh[pousr]_\w{20,}|github_pat_\w{20,}/, 'GitHub 密钥'],
  [/\b[A-Z]:[\\/](?:Users[\\/](?!你|xxx|<)|AI[\\/])/i, '本机路径'],
];
let bad = 0;
for (const [name, data] of files) {
  const text = data.toString('latin1');
  const wide = data.toString('utf8');
  for (const word of own) if (text.toLowerCase().includes(word.toLowerCase()) || wide.toLowerCase().includes(word.toLowerCase())) { bad++; console.error(`${name}:有这台电脑或账号的信息`); }
  if (/\.(js|mjs|ps1|css|html|md|txt|svg|json|cs|cmd)$/.test(name) || name === 'LICENSE') for (const [re, what] of SHAPES) if (re.test(wide)) { bad++; console.error(`${name}:像是${what}`); }
}
if (bad) throw new Error('先处理上面这些再打包');
for (const [name] of files) if (/^server\/.*\.js$/.test(name)) { const r = spawnSync(process.execPath, ['--check', path.join(ROOT, name)]); if (r.status) throw new Error(`${name} 有语法错误`); }

// ---------- ZIP ----------
function zip(entries, level = 9) {
  const parts = [];
  const list = [];
  let at = 0;
  for (const [name, data] of entries) {
    const n = Buffer.from(name);
    const body = zlib.deflateRawSync(data, { level });
    const head = Buffer.alloc(30);
    head.writeUInt32LE(0x04034b50, 0); head.writeUInt16LE(20, 4); head.writeUInt16LE(0x800, 6); head.writeUInt16LE(8, 8); head.writeUInt16LE(0x21, 12);
    head.writeUInt32LE(zlib.crc32(data), 14); head.writeUInt32LE(body.length, 18); head.writeUInt32LE(data.length, 22); head.writeUInt16LE(n.length, 26);
    const entry = Buffer.alloc(46);
    entry.writeUInt32LE(0x02014b50, 0); entry.writeUInt16LE(20, 4); head.copy(entry, 6, 4, 30); entry.writeUInt32LE(at, 42);
    parts.push(head, n, body);
    list.push(entry, n);
    at += 30 + n.length + body.length;
  }
  const dir = Buffer.concat(list);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(entries.length, 8); end.writeUInt16LE(entries.length, 10); end.writeUInt32LE(dir.length, 12); end.writeUInt32LE(at, 16);
  return Buffer.concat([...parts, dir, end]);
}

// ---------- 编译 ----------
const [major, minor] = VERSION.split('.').map(Number);
function compile(out, sources, title, resources = []) {
  const info = path.join(TEMP, 'info.cs');
  fs.writeFileSync(info, `\ufeffusing System.Reflection;\n[assembly: AssemblyTitle("${title}")]\n[assembly: AssemblyProduct("扣扣米 AI 额度表")]\n[assembly: AssemblyCompany("kokomichanchan")]\n[assembly: AssemblyCopyright("GPL-3.0")]\n[assembly: AssemblyVersion("${major}.${minor}.0.0")]\n[assembly: AssemblyFileVersion("${major}.${minor}.0.0")]\n[assembly: AssemblyInformationalVersion("${VERSION}")]\n`);
  const r = spawnSync(CSC, ['/nologo', '/target:winexe', '/optimize+', '/codepage:65001', '/platform:anycpu', `/out:${out}`, `/win32icon:${path.join(ROOT, 'web', 'icon.ico')}`, `/win32manifest:${path.join(HERE, 'app.manifest')}`,
    ...['System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.IO.Compression.dll'].map((d) => `/r:${d}`),
    ...resources.map(([file, name]) => `/resource:${file},${name}`), ...sources.map((s) => path.join(HERE, s)), info], { encoding: 'utf8' });
  if (r.status) throw new Error(`编译失败:\n${r.stdout}${r.stderr}`);
}

// ---------- 装配 ----------
const release = ['release.json', Buffer.from(JSON.stringify({ version: VERSION, node: NEEDS_NODE }))];
const signed = spawnSync('powershell.exe', ['-NoProfile', '-Command', `$s = Get-AuthenticodeSignature -LiteralPath '${process.execPath}'; "$($s.Status)|$($s.SignerCertificate.Subject)"`], { env: cleanEnv(), encoding: 'utf8' }).stdout.trim();
if (!/^Valid\|CN=OpenJS Foundation/.test(signed)) throw new Error(`运行环境的签名不对:${signed}`);
fs.mkdirSync(OUT, { recursive: true });
const update = path.join(OUT, `Kokomi-AI-Quota-Update-v${VERSION}.zip`);
fs.writeFileSync(update, zip([...files, release]));

const launcher = path.join(TEMP, LAUNCHER);
compile(launcher, ['Common.cs', 'Launcher.cs'], '扣扣米 AI 额度表');
const payload = path.join(TEMP, 'payload.zip');
const notices = Buffer.from(['LICENSE', '第三方许可.txt'].map((f) => fs.readFileSync(path.join(ROOT, f), 'utf8')).join('\n\n'));
fs.writeFileSync(payload, zip([
  ...[...files, release].map(([name, data]) => [`versions/${VERSION}/${name}`, data]),
  ['runtime/node.exe', fs.readFileSync(process.execPath)], [LAUNCHER, fs.readFileSync(launcher)], ['许可.txt', notices],
], 9));
fs.writeFileSync(path.join(TEMP, 'version.txt'), VERSION);
const setup = path.join(OUT, `Kokomi-AI-Quota-Setup-v${VERSION}.exe`);
compile(setup, ['Common.cs', 'Setup.cs'], '扣扣米 AI 额度表 安装程序', [[payload, 'payload'], [path.join(TEMP, 'version.txt'), 'version'], [path.join(ROOT, 'web', 'icon.png'), 'face']]);

// ---------- 发布说明 ----------
const line = (file) => `- \`${path.basename(file)}\`(${(fs.statSync(file).size / 1048576).toFixed(1)} MB)SHA-256:\`${createHash('sha256').update(fs.readFileSync(file)).digest('hex')}\``;
const notes = path.join(OUT, `发布说明_v${VERSION}.md`);
fs.writeFileSync(notes, `${changes}

**下载哪个**:第一次用下载 Setup 安装包;Update 是给自动更新用的,不用管。

校验码:

${line(setup)}
${line(update)}
`);
fs.rmSync(TEMP, { recursive: true, force: true });
console.log(`${files.length} 个文件\n${line(setup)}\n${line(update)}`);
