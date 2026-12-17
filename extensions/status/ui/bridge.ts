export type SshState = 'offline' | 'connecting' | 'online' | 'failed' | 'disconnecting'

export interface ServerEntry {
  id: string
  name: string
  kind: string
  host: string
  port: number
  user: string
  auth: 'password' | 'key'
  defaultPage: string
  sshState: SshState
  sshSessionId: string
}

interface ContextResult {
  dark: boolean
  forwards: { name: string; host: string; port: number }[]
}

interface ExecResult {
  exitStatus: number
  stdout: string
  stderr: string
}

type Results = {
  'host.context': ContextResult
  'host.servers': { servers: ServerEntry[] }
  'host.ssh.connect': { serverId: string; sessionId: string }
  'host.ssh.exec': ExecResult
}

type Response = { id: string; ok: boolean; result?: unknown; error?: string }
type Reply = { type: 'theme'; dark: boolean } | Response
interface WebView {
  postMessage(message: object): void
  addEventListener(type: 'message', listener: (event: MessageEvent<Reply>) => void): void
}

const host = (window as Window & { chrome?: { webview?: WebView } }).chrome?.webview
const pending = new Map<string, (reply: Response) => void>()
let sequence = 0

export function setTheme(dark: boolean) {
  document.documentElement.dataset.theme = dark ? 'dark' : 'light'
}

host?.addEventListener('message', ({ data }) => {
  if ('type' in data) {
    if (data.type === 'theme') setTheme(data.dark)
    return
  }
  pending.get(data.id)?.(data)
  pending.delete(data.id)
})

export function call<A extends keyof Results>(action: A, data: object = {}): Promise<Results[A]> {
  return new Promise((resolve, reject) => {
    if (!host) throw new Error('请从 PortBridge 的拓展市场打开 Status。')
    const id = String(++sequence)
    pending.set(id, reply => {
      if (reply.ok) resolve(reply.result as Results[A])
      else reject(new Error(reply.error))
    })
    host.postMessage({ id, action, data })
  })
}
