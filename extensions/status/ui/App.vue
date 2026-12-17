<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef } from 'vue'
import {
  Activity, ArrowDown, ArrowUp, Clock3, Cpu, HardDrive, LoaderCircle, MemoryStick,
  Network, PlugZap, RefreshCw, Server, ServerOff, TriangleAlert,
} from '@lucide/vue'
import { call, setTheme } from './bridge'
import type { ServerEntry } from './bridge'
import { SAMPLE_COMMAND, formatPercent, formatRate, formatSize, parseSample } from './metrics'
import type { Metrics } from './metrics'

type Phase = 'boot' | 'idle' | 'sampling' | 'ready' | 'error'

const REFRESH_MS = 2000
const SAMPLE_TIMEOUT_MS = 5000

const servers = ref<ServerEntry[]>([])
const selectedId = ref('')
const phase = ref<Phase>('boot')
const refreshing = ref(false)
const connecting = ref(false)
const metrics = shallowRef<Metrics>()
const error = ref('')
const updatedAt = ref<Date>()

let generation = 0
let timer: number | undefined
let disposed = false
let hasMounted = false

function isLiveServer(server: ServerEntry | undefined): server is ServerEntry {
  return !!server && server.sshState === 'online' && server.sshSessionId !== ''
}

const selected = computed(() => servers.value.find(server => server.id === selectedId.value))
const isOnline = computed(() => isLiveServer(selected.value))
const canConnect = computed(() => {
  const server = selected.value
  return !!server && !connecting.value && (server.sshState === 'offline' || server.sshState === 'failed')
})
const busy = computed(() => connecting.value || phase.value === 'boot' || refreshing.value)
const isConnecting = computed(() => connecting.value || selected.value?.sshState === 'connecting')
const isDisconnecting = computed(() => selected.value?.sshState === 'disconnecting')
const endpoint = computed(() => {
  const server = selected.value
  return server ? `${server.user}@${server.host}:${server.port}` : ''
})

const stateBadge = computed(() => {
  const server = selected.value
  if (!server) return null
  if (isConnecting.value) return { label: '连接中', tone: 'connecting' }
  if (isDisconnecting.value) return { label: '正在断开', tone: 'offline' }
  if (server.sshState === 'online') {
    return phase.value === 'error' ? { label: '读取失败', tone: 'error' } : { label: '在线', tone: 'online' }
  }
  if (server.sshState === 'failed') return { label: '连接失败', tone: 'error' }
  return { label: '未连接', tone: 'offline' }
})

const errorActionLabel = computed(() => canConnect.value ? '连接服务器' : '重试读取')
const waitingKind = computed<'connecting' | 'disconnecting' | ''>(() => {
  if (isConnecting.value) return 'connecting'
  if (isDisconnecting.value) return 'disconnecting'
  return ''
})
const offlineTitle = computed(() => selected.value?.sshState === 'failed' ? '上次连接失败' : '服务器尚未连接')
const refreshNote = computed(() => {
  if (phase.value === 'boot') return '正在读取列表'
  if (isConnecting.value) return '等待 SSH 会话'
  if (phase.value === 'ready') return '每 2 秒自动刷新'
  if (phase.value === 'sampling') return '短时采样'
  if (phase.value === 'error') return '刷新已暂停'
  return '短时采样'
})

const updatedLabel = computed(() => updatedAt.value?.toLocaleTimeString('zh-CN', {
  hour12: false, hour: '2-digit', minute: '2-digit', second: '2-digit',
}) ?? '—')

const view = computed(() => {
  const current = metrics.value
  if (!current) return undefined
  const memoryRaw = current.memory.totalBytes > 0
    ? Math.min(100, Math.max(0, current.memory.usedBytes / current.memory.totalBytes * 100)) : 0
  const diskRaw = current.disk.totalBytes > 0
    ? Math.min(100, Math.max(0, current.disk.usedBytes / current.disk.totalBytes * 100)) : 0
  const cpuRaw = Math.min(100, Math.max(0, current.cpuPercent))
  return {
    cpu: formatPercent(current.cpuPercent),
    cpuFill: `${cpuRaw}%`,
    memory: {
      used: formatSize(current.memory.usedBytes),
      total: formatSize(current.memory.totalBytes),
      percent: Math.round(memoryRaw),
      fill: `${memoryRaw}%`,
    },
    disk: {
      used: formatSize(current.disk.usedBytes),
      total: formatSize(current.disk.totalBytes),
      percent: Math.round(diskRaw),
      fill: `${diskRaw}%`,
    },
    network: {
      interface: current.network.interface,
      receive: formatRate(current.network.receiveBytesPerSecond),
      transmit: formatRate(current.network.transmitBytesPerSecond),
    },
  }
})

const liveText = computed(() => {
  if (phase.value === 'sampling') return '正在采样服务器状态。'
  if (phase.value === 'ready') return '服务器状态已连接。'
  if (phase.value === 'error') return '读取服务器状态失败。'
  return ''
})

function reason(errorValue: unknown): string {
  return errorValue instanceof Error && errorValue.message ? errorValue.message : '读取服务器状态失败。'
}

function clearTimer() {
  if (timer !== undefined) {
    window.clearTimeout(timer)
    timer = undefined
  }
}

function cancelCurrent() {
  generation += 1
  clearTimer()
  refreshing.value = false
}

function adoptServers(list: ServerEntry[]) {
  const sshServers = list.filter(server => server.kind === 'ssh')
  servers.value = sshServers
  if (!sshServers.some(server => server.id === selectedId.value)) {
    selectedId.value = (sshServers.find(isLiveServer) ?? sshServers[0])?.id ?? ''
  }
}

function schedule(gen: number, delay: number) {
  clearTimer()
  if (disposed || gen !== generation || document.visibilityState === 'hidden') return
  timer = window.setTimeout(() => {
    timer = undefined
    void runSample(gen)
  }, delay)
}

async function runSample(gen: number) {
  if (disposed || gen !== generation) return
  const server = selected.value
  if (!isLiveServer(server)) return
  clearTimer()
  refreshing.value = true
  const started = performance.now()
  const sessionId = server.sshSessionId
  try {
    const result = await call('host.ssh.exec', {
      sessionId,
      command: SAMPLE_COMMAND,
      timeoutMs: SAMPLE_TIMEOUT_MS,
    })
    if (disposed || gen !== generation) return
    if (result.exitStatus !== 0) {
      throw new Error(result.stderr.trim() || `读取服务器状态失败（退出码 ${result.exitStatus}）。`)
    }
    const next = parseSample(result.stdout)
    metrics.value = next
    updatedAt.value = new Date()
    error.value = ''
    phase.value = 'ready'
    refreshing.value = false
    const delay = Math.max(250, REFRESH_MS - (performance.now() - started))
    schedule(gen, delay)
  } catch (errorValue) {
    if (disposed || gen !== generation) return
    refreshing.value = false
    metrics.value = undefined
    updatedAt.value = undefined
    error.value = reason(errorValue)
    phase.value = 'error'
    void refreshServerState(gen)
  }
}

async function refreshServerState(gen: number) {
  try {
    const reply = await call('host.servers')
    if (disposed || gen !== generation) return
    adoptServers(reply.servers)
  } catch {
    // The sampling error is the useful message; keep it visible.
  }
}

function beginSampling() {
  cancelCurrent()
  const gen = generation
  metrics.value = undefined
  updatedAt.value = undefined
  error.value = ''
  phase.value = 'sampling'
  void runSample(gen)
}

async function loadInitial() {
  cancelCurrent()
  connecting.value = false
  metrics.value = undefined
  updatedAt.value = undefined
  error.value = ''
  phase.value = 'boot'
  try {
    const context = await call('host.context')
    if (disposed) return
    setTheme(context.dark)
    const reply = await call('host.servers')
    if (disposed) return
    adoptServers(reply.servers)
    if (isLiveServer(selected.value)) beginSampling()
    else phase.value = 'idle'
  } catch (errorValue) {
    if (disposed) return
    error.value = reason(errorValue)
    phase.value = 'error'
  }
}

function onServerChange() {
  cancelCurrent()
  metrics.value = undefined
  updatedAt.value = undefined
  error.value = ''
  if (isLiveServer(selected.value)) beginSampling()
  else phase.value = 'idle'
}

async function connectServer() {
  const server = selected.value
  if (!server || connecting.value || !canConnect.value) return
  cancelCurrent()
  const previousState = server.sshState
  metrics.value = undefined
  updatedAt.value = undefined
  error.value = ''
  phase.value = 'idle'
  connecting.value = true
  server.sshState = 'connecting'
  server.sshSessionId = ''
  try {
    const reply = await call('host.ssh.connect', { serverId: server.id })
    if (disposed || selectedId.value !== server.id) return
    server.sshState = 'online'
    server.sshSessionId = reply.sessionId
    connecting.value = false
    beginSampling()
  } catch (errorValue) {
    if (disposed || selectedId.value !== server.id) return
    connecting.value = false
    server.sshState = previousState
    error.value = reason(errorValue)
    phase.value = 'error'
  } finally {
    if (selectedId.value === server.id) connecting.value = false
  }
}

async function retryReading() {
  if (connecting.value || phase.value === 'boot' || refreshing.value) return
  cancelCurrent()
  refreshing.value = true
  try {
    const reply = await call('host.servers')
    if (disposed) return
    adoptServers(reply.servers)
    error.value = ''
    if (isLiveServer(selected.value)) beginSampling()
    else {
      phase.value = 'idle'
      metrics.value = undefined
      updatedAt.value = undefined
      refreshing.value = false
    }
  } catch (errorValue) {
    if (disposed) return
    refreshing.value = false
    metrics.value = undefined
    updatedAt.value = undefined
    error.value = reason(errorValue)
    phase.value = 'error'
  }
}

function refreshNow() {
  if (busy.value) return
  if (phase.value === 'ready' && isLiveServer(selected.value)) {
    cancelCurrent()
    error.value = ''
    void runSample(generation)
    return
  }
  void retryReading()
}

function handleErrorAction() {
  if (busy.value) return
  if (canConnect.value) void connectServer()
  else void retryReading()
}

function onVisibilityChange() {
  if (disposed) return
  if (document.visibilityState === 'hidden') {
    clearTimer()
    return
  }
  if (connecting.value || refreshing.value || phase.value === 'boot' || phase.value === 'error') return
  if (!isLiveServer(selected.value) || (phase.value !== 'ready' && phase.value !== 'sampling')) return
  clearTimer()
  void runSample(generation)
}

onMounted(() => {
  if (hasMounted) return
  hasMounted = true
  disposed = false
  document.addEventListener('visibilitychange', onVisibilityChange)
  void loadInitial()
})

onBeforeUnmount(() => {
  disposed = true
  cancelCurrent()
  document.removeEventListener('visibilitychange', onVisibilityChange)
})
</script>

<template>
  <div class="app-shell">
    <header class="page-header">
      <div class="brand">
        <span class="brand-mark" aria-hidden="true"><Activity /></span>
        <div>
          <p class="eyebrow"><span>STATUS</span><i>/</i><span>PORTBRIDGE</span></p>
          <h1>服务器状态</h1>
        </div>
      </div>
      <p class="header-note"><i aria-hidden="true"></i>基本指标 · 实时采样</p>
    </header>

    <section v-if="selected" class="hostbar" aria-label="监控目标">
      <div class="server-field">
        <label for="server-select">监控服务器</label>
        <div class="select-shell">
          <Server aria-hidden="true" />
          <select id="server-select" v-model="selectedId" :disabled="phase === 'boot' || connecting" @change="onServerChange">
            <option v-for="server in servers" :key="server.id" :value="server.id">{{ server.name }}</option>
          </select>
        </div>
      </div>
      <div class="target-meta">
        <span class="endpoint" :title="endpoint">{{ endpoint }}</span>
        <span v-if="stateBadge" class="state-pill" :class="'is-' + stateBadge.tone">
          <i aria-hidden="true"></i>{{ stateBadge.label }}
        </span>
      </div>
      <div class="host-actions">
        <div class="updated">
          <Clock3 aria-hidden="true" />
          <div>
            <span>更新于 {{ updatedLabel }}</span>
            <small>{{ refreshNote }}</small>
          </div>
        </div>
        <button class="icon refresh-button" :disabled="busy" aria-label="立即刷新" title="立即刷新" @click="refreshNow">
          <RefreshCw :class="{ spin: refreshing }" aria-hidden="true" />
        </button>
      </div>
    </section>

    <main class="stage">
      <section v-if="phase === 'boot'" class="state-panel is-connecting">
        <span class="state-symbol" aria-hidden="true"><LoaderCircle class="spin" /></span>
        <p class="state-kicker">STATUS</p>
        <h2>正在读取服务器列表</h2>
        <p class="state-text">从 PortBridge 获取可用的 SSH 连接…</p>
      </section>

      <template v-else-if="!selected">
        <section v-if="phase === 'error'" class="state-panel is-error" role="alert">
          <span class="state-symbol" aria-hidden="true"><TriangleAlert /></span>
          <p class="state-kicker">STATUS UNAVAILABLE</p>
          <h2>暂时无法打开状态面板</h2>
          <p class="state-text">{{ error || '请稍后重试。' }}</p>
          <button class="primary" @click="loadInitial"><RefreshCw aria-hidden="true" />重试</button>
        </section>
        <section v-else class="state-panel">
          <span class="state-symbol" aria-hidden="true"><ServerOff /></span>
          <p class="state-kicker">NO SSH SERVERS</p>
          <h2>还没有 SSH 服务器</h2>
          <p class="state-text">请先在 PortBridge 中添加 SSH 连接，再回到这里查看状态。</p>
          <button @click="loadInitial"><RefreshCw aria-hidden="true" />重新读取服务器</button>
        </section>
      </template>

      <template v-else>
        <section v-if="phase === 'error'" class="state-panel is-error" role="alert">
          <span class="state-symbol" aria-hidden="true"><TriangleAlert /></span>
          <p class="state-kicker">STATUS UNAVAILABLE</p>
          <h2>暂时无法读取服务器状态</h2>
          <p class="state-text">{{ error || '请稍后重试。' }}</p>
          <button class="primary" :disabled="busy" @click="handleErrorAction">
            <RefreshCw v-if="!busy" aria-hidden="true" /><LoaderCircle v-else class="spin" aria-hidden="true" />
            {{ errorActionLabel }}
          </button>
        </section>

        <section v-else-if="waitingKind" class="state-panel is-connecting">
          <span class="state-symbol" aria-hidden="true"><LoaderCircle class="spin" /></span>
          <p class="state-kicker">{{ waitingKind === 'connecting' ? 'SSH SESSION' : 'DISCONNECTING' }}</p>
          <h2>{{ waitingKind === 'connecting' ? '正在连接服务器' : '正在断开 SSH 会话' }}</h2>
          <p class="state-text">
            {{ waitingKind === 'connecting' ? '请在 PortBridge 主窗口完成认证或主机指纹确认。' : '请稍候，断开完成后再重新连接。' }}
          </p>
        </section>

        <section v-else-if="!isOnline" class="state-panel">
          <span class="state-symbol" aria-hidden="true"><ServerOff /></span>
          <p class="state-kicker">SSH OFFLINE</p>
          <h2>{{ offlineTitle }}</h2>
          <p class="state-text">连接后会复用 PortBridge 的 SSH 会话，只读取 CPU、内存、根分区和主出口网卡数据。</p>
          <button v-if="canConnect" class="primary" :disabled="busy" @click="connectServer"><PlugZap aria-hidden="true" />连接服务器</button>
        </section>

        <section v-else class="metrics-grid" aria-label="实时指标">
          <article class="metric-card card-cpu">
            <header class="card-head">
              <div class="metric-heading">
                <span class="metric-icon" aria-hidden="true"><Cpu /></span>
                <div><h2>CPU</h2><p>整机使用率</p></div>
              </div>
              <span class="card-index" aria-hidden="true">01</span>
            </header>
            <div class="metric-value" :class="{ empty: !view }">
              <span class="number">{{ view?.cpu.value ?? '—' }}</span>
              <span v-if="view" class="unit">{{ view.cpu.unit }}</span>
            </div>
            <div class="metric-foot">
              <div class="foot-line"><span>{{ view ? '最近 1 秒平均' : '正在采样…' }}</span></div>
              <div class="meter" role="progressbar" aria-label="CPU 使用率" aria-valuemin="0" aria-valuemax="100"
                   :aria-valuenow="view ? Math.round(metrics?.cpuPercent ?? 0) : undefined">
                <span :style="{ width: view?.cpuFill ?? '0%' }"></span>
              </div>
            </div>
          </article>

          <article class="metric-card card-memory">
            <header class="card-head">
              <div class="metric-heading">
                <span class="metric-icon" aria-hidden="true"><MemoryStick /></span>
                <div><h2>内存</h2><p>物理内存</p></div>
              </div>
              <span class="card-index" aria-hidden="true">02</span>
            </header>
            <div class="metric-value" :class="{ empty: !view }">
              <span class="number">{{ view?.memory.used.value ?? '—' }}</span>
              <span v-if="view" class="unit">{{ view.memory.used.unit }}</span>
            </div>
            <div class="metric-foot">
              <div class="foot-line">
                <span>共 {{ view ? `${view.memory.total.value} ${view.memory.total.unit}` : '—' }}</span>
                <strong v-if="view">{{ view.memory.percent }}%</strong>
                <small v-else>正在采样…</small>
              </div>
              <div class="meter" role="progressbar" aria-label="内存使用率" aria-valuemin="0" aria-valuemax="100"
                   :aria-valuenow="view ? view.memory.percent : undefined">
                <span :style="{ width: view?.memory.fill ?? '0%' }"></span>
              </div>
            </div>
          </article>

          <article class="metric-card card-disk">
            <header class="card-head">
              <div class="metric-heading">
                <span class="metric-icon" aria-hidden="true"><HardDrive /></span>
                <div><h2>根分区</h2><p>文件系统占用 <code>/</code></p></div>
              </div>
              <span class="card-index" aria-hidden="true">03</span>
            </header>
            <div class="metric-value" :class="{ empty: !view }">
              <span class="number">{{ view?.disk.used.value ?? '—' }}</span>
              <span v-if="view" class="unit">{{ view.disk.used.unit }}</span>
            </div>
            <div class="metric-foot">
              <div class="foot-line">
                <span>共 {{ view ? `${view.disk.total.value} ${view.disk.total.unit}` : '—' }}</span>
                <strong v-if="view">{{ view.disk.percent }}%</strong>
                <small v-else>正在采样…</small>
              </div>
              <div class="meter" role="progressbar" aria-label="根分区占用" aria-valuemin="0" aria-valuemax="100"
                   :aria-valuenow="view ? view.disk.percent : undefined">
                <span :style="{ width: view?.disk.fill ?? '0%' }"></span>
              </div>
            </div>
          </article>

          <article class="metric-card card-network">
            <header class="card-head">
              <div class="metric-heading">
                <span class="metric-icon" aria-hidden="true"><Network /></span>
                <div>
                  <h2>网络</h2>
                  <p>主出口网卡 <code v-if="view">{{ view.network.interface }}</code></p>
                </div>
              </div>
              <span class="card-index" aria-hidden="true">04</span>
            </header>
            <div class="network-body">
              <div class="flow flow-down">
                <div class="flow-head"><span class="flow-icon" aria-hidden="true"><ArrowDown /></span><span>下行</span></div>
                <div class="rate-value" :class="{ empty: !view }">
                  <span class="number">{{ view?.network.receive.value ?? '—' }}</span>
                  <span v-if="view" class="unit">{{ view.network.receive.unit }}</span>
                </div>
              </div>
              <span class="flow-separator" aria-hidden="true"></span>
              <div class="flow flow-up">
                <div class="flow-head"><span class="flow-icon" aria-hidden="true"><ArrowUp /></span><span>上行</span></div>
                <div class="rate-value" :class="{ empty: !view }">
                  <span class="number">{{ view?.network.transmit.value ?? '—' }}</span>
                  <span v-if="view" class="unit">{{ view.network.transmit.unit }}</span>
                </div>
              </div>
            </div>
            <div class="network-caption">
              <span>{{ view ? '服务器视角 · 实时速率' : '正在采样…' }}</span>
              <span>最近 1 秒平均</span>
            </div>
          </article>
        </section>
      </template>

      <span class="sr-only" aria-live="polite">{{ liveText }}</span>
    </main>
  </div>
</template>
