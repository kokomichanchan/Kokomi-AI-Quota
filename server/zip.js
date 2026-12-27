// 读 ZIP。只认最普通的那种(不分卷、不加密)
import zlib from 'node:zlib';

const LIMIT = 64 * 1024 * 1024;
const BROKEN = '这个 ZIP 打不开,重新下载一次试试';

/** 名字符合 want 的文件:[{ name, data }] */
export function unzip(buf, want = /[^/]$/) {
  let end = buf.length - 22;
  while (end >= 0 && end > buf.length - 65600 && buf.readUInt32LE(end) !== 0x06054b50) end--;
  if (end < 0 || buf.readUInt32LE(end) !== 0x06054b50) throw new Error(BROKEN);
  const files = [];
  let at = buf.readUInt32LE(end + 16);
  for (let n = buf.readUInt16LE(end + 10); n > 0; n--) {
    if (buf.readUInt32LE(at) !== 0x02014b50) throw new Error(BROKEN);
    const [method, size] = [buf.readUInt16LE(at + 10), buf.readUInt32LE(at + 20)];
    const [nameLength, extra, comment] = [buf.readUInt16LE(at + 28), buf.readUInt16LE(at + 30), buf.readUInt16LE(at + 32)];
    const local = buf.readUInt32LE(at + 42);
    const name = buf.toString('utf8', at + 46, at + 46 + nameLength);
    if (want.test(name)) {
      const start = local + 30 + buf.readUInt16LE(local + 26) + buf.readUInt16LE(local + 28);
      const raw = buf.subarray(start, start + size);
      files.push({ name, data: method ? zlib.inflateRawSync(raw, { maxOutputLength: LIMIT }) : raw });
    }
    at += 46 + nameLength + extra + comment;
  }
  return files;
}
