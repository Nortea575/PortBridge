import test from 'node:test'
import assert from 'node:assert/strict'
import { SAMPLE_COMMAND, formatPercent, formatRate, formatSize, parseSample } from '../ui/metrics.ts'
import type { DisplayUnit } from '../ui/metrics.ts'

const fields: Record<string, string> = {
  cpu_percent: '37.50',
  mem_total: '16777216000',
  mem_used: '6291456000',
  disk_total: '107374182400',
  disk_used: '53687091200',
  iface: 'eth0',
  net_rx: '1250000.25',
  net_tx: '98765.50',
}

const fieldNames = Object.keys(fields)
const numericKeys = ['cpu_percent', 'mem_total', 'mem_used', 'disk_total', 'disk_used', 'net_rx', 'net_tx'] as const

function render(entries: [string, string][], newline = true): string {
  return entries.map(([key, value]) => `${key}=${value}`).join('\n') + (newline ? '\n' : '')
}

function sample(overrides: Record<string, string> = {}, newline = true): string {
  return render(Object.entries({ ...fields, ...overrides }), newline)
}

test('parseSample 解析 CPU、内存、根磁盘与指定接口的实时速率', () => {
  const expected = {
    cpuPercent: 37.5,
    memory: { usedBytes: 6291456000, totalBytes: 16777216000 },
    disk: { usedBytes: 53687091200, totalBytes: 107374182400 },
    network: { interface: 'eth0', receiveBytesPerSecond: 1250000.25, transmitBytesPerSecond: 98765.5 },
  }
  assert.deepEqual(parseSample(sample()), expected)
  // 末尾换行可有可无；字段顺序不敏感。
  assert.deepEqual(parseSample(sample({}, false)), expected)
  assert.deepEqual(parseSample(render(Object.entries(fields).reverse())), expected)
  // 接口名原样来自 iface 字段，而不是固定值。
  assert.equal(parseSample(sample({ iface: 'enp3s0f1' })).network.interface, 'enp3s0f1')
  assert.equal(parseSample(sample({ iface: 'eth0.100' })).network.interface, 'eth0.100')
})

test('parseSample 接受合法零值、CPU 100 与 used==total', () => {
  const atLimit = parseSample(sample({ cpu_percent: '100', mem_total: '1024', mem_used: '1024', disk_total: '2048', disk_used: '2048' }))
  assert.deepEqual(atLimit, {
    cpuPercent: 100,
    memory: { usedBytes: 1024, totalBytes: 1024 },
    disk: { usedBytes: 2048, totalBytes: 2048 },
    network: { interface: 'eth0', receiveBytesPerSecond: 1250000.25, transmitBytesPerSecond: 98765.5 },
  })

  const idle = parseSample(sample({ cpu_percent: '0.00', mem_used: '0', disk_used: '0', iface: 'ens3', net_rx: '0.00', net_tx: '0' }))
  assert.deepEqual(idle, {
    cpuPercent: 0,
    memory: { usedBytes: 0, totalBytes: 16777216000 },
    disk: { usedBytes: 0, totalBytes: 107374182400 },
    network: { interface: 'ens3', receiveBytesPerSecond: 0, transmitBytesPerSecond: 0 },
  })
})

test('parseSample 拒绝空输出、格式错误、缺失、重复与未知字段', () => {
  assert.throws(() => parseSample(''), /采样结果为空/)
  assert.throws(() => parseSample('\n'), /采样结果为空/)
  assert.throws(() => parseSample('cpu_percent 1'), /格式无效/)
  assert.throws(() => parseSample('=1\n' + sample()), /格式无效/)
  assert.throws(() => parseSample(sample() + '\n'), /格式无效/)
  assert.throws(() => parseSample(sample().replace('\n', '\n\n')), /格式无效/)
  assert.throws(() => parseSample(sample().replace(/\n/g, '\r\n')), /不是有效的数字/)

  for (const key of fieldNames) {
    const missing = sample().split('\n').filter(line => !line.startsWith(`${key}=`)).join('\n')
    assert.throws(() => parseSample(missing), new RegExp(`缺少字段：${key}`), `缺少 ${key} 时应报错`)
  }

  assert.throws(() => parseSample(sample() + 'iface=eth0\n'), /重复包含字段：iface/)
  assert.throws(() => parseSample(sample().replace('net_rx=1250000.25', 'net_rx=1250000.25\nnet_rx=1')), /重复包含字段：net_rx/)
  assert.throws(() => parseSample(sample() + 'load=0.1\n'), /未知字段：load/)
})

test('parseSample 拒绝非法数字与负值，不把错误值当成 0', () => {
  const invalid = ['abc', '12abc', '1e3', 'NaN', 'Infinity', '.5', '5.', '+1', ' 1', '1 ', '1,5', '0x10', '1.2.3', '--1']
  for (const key of numericKeys) {
    for (const value of invalid) {
      assert.throws(() => parseSample(sample({ [key]: value })), /不是有效的数字/, `${key}=${JSON.stringify(value)}`)
    }
    for (const value of ['-1', '-0.5', '-0']) {
      assert.throws(() => parseSample(sample({ [key]: value })), /不能为负数/, `${key}=${value}`)
    }
    assert.throws(() => parseSample(sample({ [key]: '9'.repeat(400) })), /数值超出范围/, `${key} 超长数字`)
  }
})

test('parseSample 拒绝超出真实数据边界的值', () => {
  assert.throws(() => parseSample(sample({ cpu_percent: '100.01' })), /CPU 使用率不能超过 100/)
  assert.throws(() => parseSample(sample({ cpu_percent: '100.5' })), /CPU 使用率不能超过 100/)
  assert.throws(() => parseSample(sample({ mem_total: '1000', mem_used: '1001' })), /内存已用量不能大于总量/)
  assert.throws(() => parseSample(sample({ mem_total: '0', mem_used: '0.5' })), /内存已用量不能大于总量/)
  assert.throws(() => parseSample(sample({ disk_total: '1000', disk_used: '1000.5' })), /根分区已用量不能大于总量/)
  assert.throws(() => parseSample(sample({ disk_total: '0', disk_used: '1' })), /根分区已用量不能大于总量/)
  assert.throws(() => parseSample(sample({ iface: '' })), /值为空/)
  assert.throws(() => parseSample(sample({ iface: '   ' })), /网卡接口名为空/)
  assert.throws(() => parseSample(sample({ iface: 'eth 0' })), /网卡接口名无效/)
  assert.throws(() => parseSample(sample({ iface: 'eth0\t' })), /网卡接口名无效/)
})

test('formatPercent 固定 1 位小数并拒绝越界值', () => {
  assert.deepEqual(formatPercent(0), { value: '0.0', unit: '%' })
  assert.deepEqual(formatPercent(37.5), { value: '37.5', unit: '%' })
  assert.deepEqual(formatPercent(42.34), { value: '42.3', unit: '%' })
  assert.deepEqual(formatPercent(42.36), { value: '42.4', unit: '%' })
  assert.deepEqual(formatPercent(99.94), { value: '99.9', unit: '%' })
  assert.deepEqual(formatPercent(99.96), { value: '100.0', unit: '%' })
  assert.deepEqual(formatPercent(100), { value: '100.0', unit: '%' })
  for (const bad of [-0.1, 100.1, Number.NaN, Number.POSITIVE_INFINITY, Number.NEGATIVE_INFINITY]) {
    assert.throws(() => formatPercent(bad), RangeError)
  }
  assert.throws(() => formatPercent(100.1), /百分比/)
  assert.throws(() => formatPercent(-1), /百分比/)
})

function assertUnits(format: (value: number) => DisplayUnit, cases: [number, string, string][]): void {
  for (const [input, value, unit] of cases) {
    assert.deepEqual(format(input), { value, unit }, `输入 ${input}`)
  }
}

test('formatSize 使用 1024 进制并按大小保留有效位、去除多余尾随零', () => {
  assertUnits(formatSize, [
    [0, '0', 'B'],
    [1, '1', 'B'],
    [1023, '1023', 'B'],
    [1024, '1', 'KB'],
    [1100, '1.07', 'KB'],
    [1280, '1.25', 'KB'],
    [1536, '1.5', 'KB'],
    [10 * 1024, '10', 'KB'],
    [12.5 * 1024, '12.5', 'KB'],
    [100 * 1024, '100', 'KB'],
    [100.6 * 1024, '101', 'KB'],
    [1024 ** 2, '1', 'MB'],
    [1.25 * 1024 ** 2, '1.25', 'MB'],
    [1024 ** 3, '1', 'GB'],
    [1024 ** 4, '1', 'TB'],
    [1.5 * 1024 ** 4, '1.5', 'TB'],
    [1024 ** 5, '1024', 'TB'],
  ])
})

test('formatRate 使用 1024 进制、B/s 取整且单位最高到 GB/s', () => {
  assertUnits(formatRate, [
    [0, '0', 'B/s'],
    [0.4, '0', 'B/s'],
    [12.6, '13', 'B/s'],
    [512, '512', 'B/s'],
    [1023.4, '1023', 'B/s'],
    [1024, '1', 'KB/s'],
    [1536, '1.5', 'KB/s'],
    [12.5 * 1024, '12.5', 'KB/s'],
    [100.6 * 1024, '101', 'KB/s'],
    [1.25 * 1024 ** 2, '1.25', 'MB/s'],
    [1024 ** 3, '1', 'GB/s'],
    [100 * 1024 ** 3, '100', 'GB/s'],
    [1024 ** 4, '1024', 'GB/s'],
    [1.5 * 1024 ** 4, '1536', 'GB/s'],
  ])
})

test('formatSize 与 formatRate 拒绝负数和非有限数字', () => {
  for (const fn of [formatSize, formatRate]) {
    for (const bad of [-1, -0.001, Number.NaN, Number.POSITIVE_INFINITY, Number.NEGATIVE_INFINITY]) {
      assert.throws(() => fn(bad), RangeError, `${fn.name}(${bad})`)
    }
  }
  assert.throws(() => formatSize(-1), /非负有限数字/)
  assert.throws(() => formatRate(-1), /非负有限数字/)
})

test('SAMPLE_COMMAND 是固定只读的 POSIX sh 脚本，覆盖所需数据源与输出字段', () => {
  assert.equal(typeof SAMPLE_COMMAND, 'string')
  assert.match(SAMPLE_COMMAND, /^set -eu\n/)
  for (const path of ['/proc/stat', '/proc/uptime', '/proc/net/route', '/proc/net/dev', '/proc/meminfo']) {
    assert.ok(SAMPLE_COMMAND.includes(path), `缺少数据源 ${path}`)
  }
  assert.ok(SAMPLE_COMMAND.includes('df -Pk /'))
  assert.ok(SAMPLE_COMMAND.includes('sleep 1'))
  assert.ok(SAMPLE_COMMAND.includes('MemTotal:'))
  assert.ok(SAMPLE_COMMAND.includes('MemAvailable:'))
  assert.ok(SAMPLE_COMMAND.includes('$1 == "cpu"'))
  assert.ok(SAMPLE_COMMAND.includes('i != 5 && i != 6'))
  assert.ok(SAMPLE_COMMAND.includes('%.2f'))
  // 命令实际打印的 key 必须与 parseSample 的字段集合一一对应。
  const printedKeys = [...SAMPLE_COMMAND.matchAll(/printf "([a-z_]+)=/g)].map(match => match[1]).sort()
  assert.deepEqual(printedKeys, [...fieldNames].sort())
  assert.equal(SAMPLE_COMMAND.includes('guest'), false)
})

test('SAMPLE_COMMAND 不插入用户或服务器字段，也不依赖提权、写文件或额外工具', () => {
  assert.equal(SAMPLE_COMMAND.includes('${'), false)
  assert.doesNotMatch(SAMPLE_COMMAND, /\b(?:serverId|sessionId|password|privateKey|profile|serverHost)\b/i)
  for (const token of ['sudo', 'python', 'jq', 'curl', 'wget', 'apt-get', 'yum', 'dnf', 'touch ', 'mkdir ', 'tee ', 'rm ', 'mv ', 'cp ', 'sed -i', '/etc/', '/tmp/', '/var/', '/home/']) {
    assert.equal(SAMPLE_COMMAND.includes(token), false, `命令不应包含 ${JSON.stringify(token)}`)
  }
  assert.equal(SAMPLE_COMMAND.split('df -Pk /').length - 1, 1)
  // 这是一个不可参数化的常量：没有任何函数/模板占位符可用于拼接输入。
  assert.equal(/`|\$\{/.test(SAMPLE_COMMAND), false)
})
