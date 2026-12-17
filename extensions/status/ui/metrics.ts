export interface Metrics {
  cpuPercent: number
  memory: { usedBytes: number; totalBytes: number }
  disk: { usedBytes: number; totalBytes: number }
  network: { interface: string; receiveBytesPerSecond: number; transmitBytesPerSecond: number }
}

export interface DisplayUnit { value: string; unit: string }

/**
 * 通过 host.ssh.exec 发送给 Linux 远端的固定只读 POSIX sh 采样命令。
 *
 * 约 1 秒窗口内的两个快照：
 * - CPU：/proc/stat 首个 cpu 行的 user..steal 前 8 个字段，total 为其和，
 *   busy 为除 idle、iowait 外的 6 个字段之和；不读取 guest/guest_nice。
 * - 网络：/proc/net/route 中 Destination、Mask 为 0 且 Flags 带 UP 位的路由，
 *   取 Metric 最小者（并列取先出现者）的接口；再从 /proc/net/dev 读取该接口的
 *   rx/tx 字节差值，除以两个快照之间 /proc/uptime 的读数差。
 * - 内存：/proc/meminfo 的 (MemTotal - MemAvailable) kB。
 * - 根分区：df -Pk / 的 1024 字节块总量与已用量。
 *
 * 输出固定 8 行 key=value（字节与速率为十进制数字，不带单位）：
 * cpu_percent=、mem_total=、mem_used=、disk_total=、disk_used=、iface=、net_rx=、net_tx=。
 * 任何读取、解析或快照异常都以非零状态退出，且不输出部分结果。
 */
export const SAMPLE_COMMAND: string = String.raw`set -eu
cpu_snapshot() {
  awk 'BEGIN { ok = 0 } $1 == "cpu" { if (NF < 9) exit 1; total = 0; busy = 0; for (i = 2; i <= 9; i++) { if ($i !~ /^[0-9]+$/) exit 1; v = $i + 0; total += v; if (i != 5 && i != 6) busy += v } if (total <= 0) exit 1; printf "%.0f %.0f\n", total, busy; ok = 1; exit } END { if (!ok) exit 1 }' /proc/stat
}
uptime_seconds() {
  awk 'BEGIN { ok = 0 } { if ($1 !~ /^[0-9]+([.][0-9]+)?$/) exit 1; print $1; ok = 1; exit } END { if (!ok) exit 1 }' /proc/uptime
}
default_interface() {
  awk 'BEGIN { best = 0; iface = "" } NR > 1 && $2 == "00000000" && $8 == "00000000" { f = $4; if (f !~ /^[0-9A-Fa-f]+$/ || $7 !~ /^[0-9]+$/) next; v = 0; for (i = 1; i <= length(f); i++) v = v * 16 + index("0123456789ABCDEF", toupper(substr(f, i, 1))) - 1; if (v % 2 != 1) next; m = $7 + 0; if (iface == "" || m < best) { best = m; iface = $1 } } END { if (iface == "") exit 1; print iface }' /proc/net/route
}
net_snapshot() {
  IFACE="$1" awk 'BEGIN { want = ENVIRON["IFACE"]; ok = 0 } { if ($1 != (want ":")) next; if (NF < 10 || $2 !~ /^[0-9]+$/ || $10 !~ /^[0-9]+$/) exit 1; printf "%.0f %.0f\n", $2 + 0, $10 + 0; ok = 1; exit } END { if (!ok) exit 1 }' /proc/net/dev
}
mem_snapshot() {
  awk 'BEGIN { have_total = 0; have_avail = 0 } $1 == "MemTotal:" { if (NF < 2 || $2 !~ /^[0-9]+$/) exit 1; total = $2 + 0; have_total = 1 } $1 == "MemAvailable:" { if (NF < 2 || $2 !~ /^[0-9]+$/) exit 1; avail = $2 + 0; have_avail = 1 } END { if (!have_total || !have_avail || avail > total) exit 1; printf "%.0f %.0f\n", total, total - avail }' /proc/meminfo
}
disk_snapshot() {
  df -Pk / | awk 'BEGIN { ok = 0 } NR == 1 { next } NF == 6 && $NF == "/" { if (ok) exit 1; if ($2 !~ /^[0-9]+$/ || $3 !~ /^[0-9]+$/) exit 1; t = $2 + 0; u = $3 + 0; if (u > t) exit 1; printf "%.0f %.0f\n", t, u; ok = 1 } END { if (!ok) exit 1 }'
}
c1=$(cpu_snapshot)
iface=$(default_interface)
t1=$(uptime_seconds)
n1=$(net_snapshot "$iface")
m=$(mem_snapshot)
d=$(disk_snapshot)
sleep 1
c2=$(cpu_snapshot)
n2=$(net_snapshot "$iface")
t2=$(uptime_seconds)
set -- $c1
c1_total=$1
c1_busy=$2
set -- $c2
c2_total=$1
c2_busy=$2
set -- $n1
rx1=$1
tx1=$2
set -- $n2
rx2=$1
tx2=$2
set -- $m
mem_total_kb=$1
mem_used_kb=$2
set -- $d
disk_total_kb=$1
disk_used_kb=$2
IFACE="$iface" awk -v c1t="$c1_total" -v c1b="$c1_busy" -v c2t="$c2_total" -v c2b="$c2_busy" -v t1="$t1" -v t2="$t2" -v rx1="$rx1" -v tx1="$tx1" -v rx2="$rx2" -v tx2="$tx2" -v mt="$mem_total_kb" -v mu="$mem_used_kb" -v dt="$disk_total_kb" -v du="$disk_used_kb" 'BEGIN {
  cpu_total = c2t - c1t
  cpu_busy = c2b - c1b
  elapsed = t2 - t1
  rx_delta = rx2 - rx1
  tx_delta = tx2 - tx1
  if (cpu_total <= 0 || cpu_busy < 0 || cpu_busy > cpu_total || elapsed <= 0 || rx_delta < 0 || tx_delta < 0) exit 1
  net = ENVIRON["IFACE"]
  printf "cpu_percent=%.2f\n", cpu_busy / cpu_total * 100
  printf "mem_total=%.0f\n", mt * 1024
  printf "mem_used=%.0f\n", mu * 1024
  printf "disk_total=%.0f\n", dt * 1024
  printf "disk_used=%.0f\n", du * 1024
  printf "iface=%s\n", net
  printf "net_rx=%.2f\n", rx_delta / elapsed
  printf "net_tx=%.2f\n", tx_delta / elapsed
}'`

const FIELD_NAMES = ['cpu_percent', 'mem_total', 'mem_used', 'disk_total', 'disk_used', 'iface', 'net_rx', 'net_tx'] as const
type FieldName = (typeof FIELD_NAMES)[number]

const NON_NEGATIVE_NUMBER = /^\d+(\.\d+)?$/

function parseFieldNumber(key: FieldName, raw: string): number {
  if (/^-\d+(\.\d+)?$/.test(raw)) throw new Error(`采样结果字段 ${key} 不能为负数。`)
  if (!NON_NEGATIVE_NUMBER.test(raw)) throw new Error(`采样结果字段 ${key} 不是有效的数字：${raw}`)
  const value = Number(raw)
  if (!Number.isFinite(value)) throw new Error(`采样结果字段 ${key} 的数值超出范围。`)
  return value
}

/**
 * 解析 SAMPLE_COMMAND 的输出。只容忍末尾一个换行；字段必须恰好是命令输出的 8 个 key，
 * 缺失、重复、未知字段、非法数字、负值、超界与空接口名都会抛出中文 Error。
 */
export function parseSample(stdout: string): Metrics {
  const text = stdout.endsWith('\n') ? stdout.slice(0, -1) : stdout
  if (text === '') throw new Error('采样结果为空。')

  const values = new Map<FieldName, string>()
  for (const line of text.split('\n')) {
    const separator = line.indexOf('=')
    if (separator <= 0) throw new Error('采样结果格式无效。')
    const key = line.slice(0, separator)
    if (!(FIELD_NAMES as readonly string[]).includes(key)) throw new Error(`采样结果包含未知字段：${key}`)
    if (values.has(key as FieldName)) throw new Error(`采样结果重复包含字段：${key}`)
    const raw = line.slice(separator + 1)
    if (raw === '') throw new Error(`采样结果字段 ${key} 的值为空。`)
    values.set(key as FieldName, raw)
  }
  for (const key of FIELD_NAMES) {
    if (!values.has(key)) throw new Error(`采样结果缺少字段：${key}`)
  }

  const cpuPercent = parseFieldNumber('cpu_percent', values.get('cpu_percent')!)
  if (cpuPercent > 100) throw new Error('CPU 使用率不能超过 100。')

  const memTotal = parseFieldNumber('mem_total', values.get('mem_total')!)
  const memUsed = parseFieldNumber('mem_used', values.get('mem_used')!)
  if (memUsed > memTotal) throw new Error('内存已用量不能大于总量。')

  const diskTotal = parseFieldNumber('disk_total', values.get('disk_total')!)
  const diskUsed = parseFieldNumber('disk_used', values.get('disk_used')!)
  if (diskUsed > diskTotal) throw new Error('根分区已用量不能大于总量。')

  const networkInterface = values.get('iface')!
  if (networkInterface.trim() === '') throw new Error('采样结果中的网卡接口名为空。')
  if (/\s/.test(networkInterface)) throw new Error('采样结果中的网卡接口名无效。')

  const receive = parseFieldNumber('net_rx', values.get('net_rx')!)
  const transmit = parseFieldNumber('net_tx', values.get('net_tx')!)

  return {
    cpuPercent,
    memory: { usedBytes: memUsed, totalBytes: memTotal },
    disk: { usedBytes: diskUsed, totalBytes: diskTotal },
    network: {
      interface: networkInterface,
      receiveBytesPerSecond: receive,
      transmitBytesPerSecond: transmit,
    },
  }
}

export function formatPercent(percent: number): DisplayUnit {
  if (!Number.isFinite(percent) || percent < 0 || percent > 100) {
    throw new RangeError('百分比必须是 0 到 100 之间的有限数字。')
  }
  return { value: percent.toFixed(1), unit: '%' }
}

const SIZE_UNITS = ['B', 'KB', 'MB', 'GB', 'TB'] as const
const RATE_UNITS = ['B/s', 'KB/s', 'MB/s', 'GB/s'] as const

function formatBytes(input: number, units: readonly string[], integerBase: boolean, label: string): DisplayUnit {
  if (!Number.isFinite(input) || input < 0) throw new RangeError(`${label}必须是非负有限数字。`)

  let scaled = input
  let index = 0
  while (scaled >= 1024 && index < units.length - 1) {
    scaled /= 1024
    index += 1
  }

  // 结果 >=100 不保留小数，>=10 至多 1 位，<10 至多 2 位；B/s 一律取整。
  let digits: number
  if (integerBase && index === 0) digits = 0
  else if (scaled >= 100) digits = 0
  else if (scaled >= 10) digits = 1
  else digits = 2

  let value = scaled.toFixed(digits)
  if (value.includes('.')) value = value.replace(/0+$/, '').replace(/\.$/, '')
  return { value, unit: units[index]! }
}

export function formatSize(bytes: number): DisplayUnit {
  return formatBytes(bytes, SIZE_UNITS, false, '字节数')
}

export function formatRate(bytesPerSecond: number): DisplayUnit {
  return formatBytes(bytesPerSecond, RATE_UNITS, true, '速率')
}
