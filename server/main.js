// 1.05 和以前的版本用 Node.js 跑,它们更新、重启时启动的是这个文件。现在的后台是 AIQuota.exe,
// 这里只做中间人:把它叫起来,把旧版的话传给它。全新安装的用不到,但要一直留着:旧版可能隔很久才更新。
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const ROOT = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const EXE = path.join(ROOT, 'AIQuota.exe');
const read = (...at) => { try { return fs.readFileSync(path.join(...at), 'utf8').trim(); } catch { return ''; } };

if (!process.env.AIQ_HANDOVER || !process.send) {
  // 旧的启动器直接启动它:叫起来就走
  const child = spawn(EXE, process.argv.slice(2), { detached: true, windowsHide: true, stdio: 'ignore' });
  child.on('error', (e) => { console.error(e.message); process.exit(1); });
  child.on('spawn', () => process.exit(0));
} else {
  // 更新或重启:旧版等着我们说准备好了,再把端口和悬浮窗交过来
  const child = spawn(EXE, [], { detached: true, windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'] });
  child.on('error', (e) => { console.error(e.message); process.exit(1); });
  child.on('exit', () => process.exit(1)); // 它没了,旧版看到我们也没了,就会还原
  child.stdin.on('error', () => {});
  const orphan = () => process.exit(1); // 旧版没了:我们一走,它也会跟着退出
  process.once('disconnect', orphan);
  child.stdout.once('data', () => process.send('ready'));
  process.once('message', (given) => {
    process.off('disconnect', orphan);
    // leash:旧版觉得没换成时只会结束我们,它发现我们没了就马上退出,好让旧版还原
    child.stdout.once('data', async () => { // 它收到了
      if (process.connected) process.disconnect();
      const version = read(ROOT, 'version.txt');
      const data = process.env.AIQ_HOME || path.join(os.homedir(), '.ai-quota');
      const settled = () => {
        try { const r = JSON.parse(read(data, 'update-result.json')); if (r.ok && r.version === version) return true; } catch {}
        return read(path.dirname(path.dirname(ROOT)), 'current.txt') === version;
      };
      // 重启(after)不用等;更新要等旧版那边确认换成了才松手
      for (const end = Date.now() + 120e3; !given.after && !settled() && Date.now() < end;) await new Promise((resolve) => setTimeout(resolve, 200));
      child.stdin.end('free\n', () => process.exit(0));
    });
    child.stdin.write(`${JSON.stringify({ ...given, leash: true })}\n`);
  });
}
