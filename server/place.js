// 这一份程序是哪一版、装在哪里。
// 安装版的文件夹:
//   扣扣米AI额度表.exe    启动器
//   current.txt           现在用哪一版
//   runtime\node.exe      自带的运行环境
//   versions\1.00\        一版程序一个文件夹,更新就是在旁边再放一个
// 直接拿源码运行的没有 versions 这一层,只提示有新版,不会自己去改文件。
import fs from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { fileURLToPath } from 'node:url';

export const ROOT = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
export const VERSION = fs.readFileSync(path.join(ROOT, 'version.txt'), 'utf8').trim();
export const LAUNCHER = '扣扣米AI额度表.exe';

const home = path.dirname(path.dirname(ROOT));
export const INSTALL = path.basename(path.dirname(ROOT)) === 'versions' && fs.existsSync(path.join(home, 'current.txt'))
  ? { root: home, versions: path.dirname(ROOT), current: path.join(home, 'current.txt'), launcher: path.join(home, LAUNCHER) }
  : null;

/** 比较「1.09」和「1.10」这样的版本号:a 新返回正数,一样返回 0 */
export function compareVersions(a, b) {
  const [x, y] = [a, b].map((v) => String(v).split('.').map(Number));
  for (let i = 0; i < Math.max(x.length, y.length); i++) if ((x[i] || 0) !== (y[i] || 0)) return (x[i] || 0) - (y[i] || 0);
  return 0;
}

const print = (files) => {
  const sum = createHash('sha1');
  for (const file of files) sum.update(`${path.basename(file)}\0`).update(fs.readFileSync(file));
  return sum.digest('hex').slice(0, 12);
};
const filesIn = (dir, name) => fs.readdirSync(dir).filter((f) => name.test(f)).sort().map((f) => path.join(dir, f));

/** 悬浮窗用到的文件的指纹:新旧两版一样,更新时悬浮窗就不用重开 */
export const widgetPrint = (root = ROOT) => print([
  ...['widget.ps1', 'strip.ps1', 'window.ps1'].map((f) => path.join(root, 'server', f)), ...filesIn(path.join(root, 'web'), /^icon.*\.png$/),
]);
/** 网页文件的指纹:变了,已经打开的页面才需要重新载入 */
export const pagePrint = (root = ROOT) => print(filesIn(path.join(root, 'web'), /\.(js|css|html)$/));
