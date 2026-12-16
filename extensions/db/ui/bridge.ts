export const engines = {
  mysql: { name: 'MySQL / MariaDB', port: 3306 },
  postgres: { name: 'PostgreSQL', port: 5432 },
  sqlserver: { name: 'SQL Server', port: 1433 },
  sqlite: { name: 'SQLite', port: 0 },
}
export type Engine = keyof typeof engines
export interface Forward { name: string; host: string; port: number }
export interface Credentials {
  engine: Engine
  database: string
  create?: boolean
  host?: string
  port?: number
  user?: string
  password?: string
  windowsAuth?: boolean
  tls?: 'verify' | 'require' | 'off'
}
export interface Table { schema: string; name: string; type: 'table' | 'view' }
export interface Column {
  name: string
  type: string
  primaryKey: boolean
  nullable: boolean
  generated: boolean
  binary: boolean
}
export type Row = (string | null)[]
export interface Page { columns: Column[]; rows: Row[]; more: boolean; editable: boolean }
export interface Query { columns: string[]; rows: Row[]; truncated: boolean }
interface Status { connected: boolean; transaction: boolean }
export interface Session extends Status { database: string; engine: Engine; version: string }
interface Mutation { affected: number; transaction: boolean }
type Results = {
  'host.context': { dark: boolean; forwards: Forward[] }
  'host.openFile': string
  'host.saveFile': string
  'host.dirty': null
  'db.connect': Session
  'db.tables': { tables: Table[] }
  'db.rows': Page
  'db.execute': Mutation & { sets: Query[]; warning?: string }
  'db.cancel': { cancelled: boolean }
} & Record<'db.insert' | 'db.update' | 'db.delete', Mutation>
  & Record<'db.begin' | 'db.commit' | 'db.rollback' | 'db.disconnect' | 'db.status', Status>

type Reply = { type: 'theme'; dark: boolean } | { id: string; ok: boolean; result?: unknown; error?: string }
interface WebView {
  postMessage(message: object): void
  addEventListener(event: 'message', listener: (e: MessageEvent<Reply>) => void): void
}
const host = (window as Window & { chrome?: { webview?: WebView } }).chrome?.webview
const pending = new Map<string, (message: Exclude<Reply, { type: 'theme' }>) => void>()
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
    if (!host) throw new Error('请从 PortBridge 的拓展市场打开 DB 管理。')
    const id = String(++sequence)
    pending.set(id, reply => {
      if (reply.ok) resolve(reply.result as Results[A])
      else reject(new Error(reply.error))
    })
    host.postMessage({ id, action, data })
  })
}
