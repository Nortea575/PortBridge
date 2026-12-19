import { computed, ref, shallowReactive, shallowRef } from 'vue'

export type Theme = 'system' | 'light' | 'dark'
export type Protocol = 'ssh' | 'ftp' | 'ftps'
export type Status = 'offline' | 'connecting' | 'online' | 'disconnecting' | 'failed'
export type Page = 'terminal' | 'files' | 'forward'

export interface Rule {
  id: string
  name: string
  enabled: boolean
  localPort: number
  targetHost: string
  targetPort: number
  protocol: 'http' | 'https' | 'tcp'
  path: string
}

export interface Profile {
  id: string
  name: string
  host: string
  port: number
  user: string
  auth: 'password' | 'key'
  kind: Protocol
  defaultPage: Page | 'auto'
  keyPath: string
  rules: Rule[]
}

export interface Connection {
  ssh: Status
  sshId: string
  files: Status
  fileId: string
  activeRuleIds: string[]
  startingRuleIds: string[]
  ruleErrors: Record<string, string>
  terminalIds: string[]
  busy: boolean
}

export interface MarketItem {
  id: string
  name: string
  description: string
  version: string
  minHostVersion: string
  installed: string
  available: boolean
  compatible: boolean
  canOpen: boolean
  running: boolean
  upgrade: boolean
  size: number
}

export interface State {
  profiles: Profile[]
  selectedId: string
  theme: Theme
  dark: boolean
  startWithWindows: boolean
  checkUpdatesOnStartup: boolean
  version: string
  updateMessage: string
  updateAvailable: boolean
  checking: boolean
  update: {
    version: string, size: number, received: number, canInstall: boolean, busy: boolean, canCancel: boolean
    phase: 'idle' | 'downloading' | 'confirming' | 'installing'
  }
  market: {
    message: string, error: boolean, tag: string, warnings: string[]
    action: string, target: string, received: number, size: number, items: MarketItem[]
  }
  connections: Record<string, Connection>
}

export interface Entry {
  name: string
  path: string
  isDirectory: boolean
  isLink: boolean
  size: number
  modified: string | null
  permissions?: string | null
  owner?: string | null
  hidden?: boolean
  error?: string | null
}

export interface Listing {
  path: string
  parent: string | null
  entries: Entry[]
}

export interface Transfer {
  id: string
  fromProfileId: string
  fromSessionId: string
  toProfileId: string
  toSessionId: string
  mode: 'relay' | 'direct' | 'sync'
  source: string
  destination: string
  status: 'queued' | 'running' | 'paused' | 'completed' | 'failed' | 'cancelled' | 'skipped'
  bytes: number
  total: number
  speed: number
  eta: number | null
  canResume: boolean
  error: string | null
}

type Output = { profileId: string; sessionId: string; terminalId: string; seq: number; bytes: string }
type HostMessage =
  | { type: 'response'; id: string; ok: boolean; result: unknown; error: string }
  | { type: 'state'; state: State }
  | { type: 'log'; profileId: string; message: string }
  | { type: 'transfer'; transfer: Transfer }
  | ({ type: 'terminal.output' } & Output)
  | ({ type: 'terminal.closed' } & Pick<Output, 'profileId' | 'sessionId' | 'terminalId'>)
  | { type: 'app.reviewDraft' }

interface WebView {
  postMessage: (message: object) => void
  addEventListener: (event: 'message', listener: (e: MessageEvent<HostMessage>) => void) => void
}
const host = (window as Window & {chrome?: {webview?: WebView}}).chrome?.webview
const pending = new Map<string, {resolve: (value: any) => void; reject: (error: Error) => void}>()
export const terminals = new Map<string, {
  profileId: string
  sessionId: string
  write: (bytes: Uint8Array, ack: () => void) => void
  close: () => void
}>()
export const transfers = shallowReactive(new Map<string, Transfer>())
export const running = (t:Transfer) => t.status==='queued' || t.status==='running'
export const activeTransfers = computed(() => [...transfers.values()].filter(running))
export const folderChanges = shallowReactive(new Map<string, number>())
export function filesChanged(id:string) {
  folderChanges.set(id, (folderChanges.get(id) ?? 0) + 1)
}
export const logs = shallowReactive<{profileId: string; message: string}[]>([])
export const state = shallowRef<State>()
export const offline: Connection = {
  ssh:'offline', sshId:'', files:'offline', fileId:'', activeRuleIds:[], startingRuleIds:[], ruleErrors:{}, terminalIds:[], busy:false,
}
export const statusLabel: Record<Status, string> = { offline:'未连接', online:'已连接', connecting:'连接中', disconnecting:'正在断开', failed:'连接失败' }
export const protocols: Record<Protocol, string> = { ssh:'SSH / SFTP', ftp:'FTP', ftps:'显式 FTPS' }
export const current = computed(() => state.value?.profiles.find(p => p.id === state.value?.selectedId))
export const notice = ref<{message: string; error: boolean}>()
let noticeTimer: number
export function notify(message: string, error = false) {
  window.clearTimeout(noticeTimer)
  notice.value = { message, error }
  noticeTimer = window.setTimeout(() => { notice.value = undefined }, error ? 6500 : 2400)
}
export function connection(id: string) {
  return state.value?.connections[id] ?? offline
}
export function online(c: Connection) {
  return c.ssh === 'online' || c.files === 'online'
}
export function active(c: Connection) {
  return online(c) || c.busy || [c.ssh, c.files].some(s => s === 'connecting' || s === 'disconnecting')
}
export function address(p: Profile) {
  const host = p.host.includes(':') && !p.host.startsWith('[') ? '[' + p.host + ']' : p.host
  return p.user + '@' + host + ':' + p.port
}
export function formatSize(n: number) {
  if (n < 1024) return n + ' B'
  const power = Math.min(4, Math.floor(Math.log(n) / Math.log(1024)))
  return (n / 1024 ** power).toFixed(1) + ' ' + ['B', 'KB', 'MB', 'GB', 'TB'][power]
}
export function request<T = void>(action: string, profileId?: string, data: object = {}, sessionId?: string): Promise<T> {
  const id = crypto.randomUUID()
  return new Promise<T>((resolve, reject) => {
    pending.set(id, {resolve, reject})
    host!.postMessage({id, action, profileId, sessionId, data})
  })
}
export function send(action: string, profileId: string | undefined, data: object, sessionId?: string) {
  host!.postMessage({action, profileId, sessionId, data})
}
export function report(error: Error, profileId?: string) {
  if (error.message === '已取消') return
  const target = state.value?.profiles.find(p => p.id === profileId)
  notify((target && current.value?.id !== profileId ? target.name + ' · ' : '') + error.message, true)
}
export function perform(action: string, profileId?: string, data: object = {}, sessionId?: string) {
  return request(action, profileId, data, sessionId).catch(error => report(error, profileId))
}

export async function start() {
  if (!host) throw new Error('请从 PortBridge 桌面应用打开工作区。')
  host.addEventListener('message', ({data: e}) => {
    switch (e.type) {
      case 'response': {
        const job = pending.get(e.id)
        if (!job) return
        pending.delete(e.id)
        if (e.ok) job.resolve(e.result)
        else job.reject(new Error(e.error))
        break
      }
      case 'state': state.value = e.state; break
      case 'log':
        logs.unshift({profileId: e.profileId, message: e.message})
        if (logs.length > 1000) logs.length = 1000
        break
      case 'transfer': {
        transfers.set(e.transfer.id, e.transfer)
        if (e.transfer.status === 'completed') filesChanged(e.transfer.toProfileId)
        break
      }
      case 'terminal.closed':
      case 'terminal.output': {
        const tab = terminals.get(e.terminalId)
        const belongs = tab?.sessionId === e.sessionId && tab.profileId === e.profileId
        if (e.type === 'terminal.closed') {
          if (belongs) tab.close()
        } else {
          const ack = () => send('terminal.ack', e.profileId, {terminalId: e.terminalId, seq: e.seq}, e.sessionId)
          if (belongs) tab.write(Uint8Array.from(atob(e.bytes), c => c.charCodeAt(0)), ack)
          else ack()
        }
      }
    }
  })
  state.value = await request<State>('app.ready')
}

type Prompt = { title: string; body: string; accept: string; alternate?: string; danger?: boolean; complete: (choice: number) => void }
export const prompt = shallowRef<Prompt>()
export function ask(title: string, body: string, accept: string, options: Pick<Prompt, 'alternate' | 'danger'> = {}) {
  return new Promise<number>(resolve => {
    prompt.value = { title, body, accept, ...options, complete(choice) {
      prompt.value = undefined
      resolve(choice)
    } }
  })
}
