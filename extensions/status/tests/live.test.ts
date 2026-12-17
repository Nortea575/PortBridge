import { test } from 'node:test'
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { SAMPLE_COMMAND, parseSample } from '../ui/metrics.ts'

test('sample command reads a live Linux host', { skip: process.platform !== 'linux' }, () => {
  const stdout = execFileSync('/bin/sh', ['-c', SAMPLE_COMMAND], {
    encoding: 'utf8',
    timeout: 6000,
    maxBuffer: 64 * 1024,
  })
  const metrics = parseSample(stdout)

  assert.ok(metrics.cpuPercent >= 0 && metrics.cpuPercent <= 100)
  assert.ok(metrics.memory.usedBytes > 0 && metrics.memory.usedBytes <= metrics.memory.totalBytes)
  assert.ok(metrics.disk.usedBytes > 0 && metrics.disk.usedBytes <= metrics.disk.totalBytes)
  assert.ok(metrics.network.interface.length > 0 && !/\s/.test(metrics.network.interface))
  assert.ok(Number.isFinite(metrics.network.receiveBytesPerSecond) && metrics.network.receiveBytesPerSecond >= 0)
  assert.ok(Number.isFinite(metrics.network.transmitBytesPerSecond) && metrics.network.transmitBytesPerSecond >= 0)
})
