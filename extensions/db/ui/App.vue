<script setup lang="ts">
import { computed, nextTick, ref, shallowRef, watch } from 'vue'
import { Check, ChevronLeft, ChevronRight, CircleAlert, Columns3, Database, Eye, KeyRound, ListTree, LoaderCircle, PanelLeft, Pencil, Plus, RefreshCw, RotateCcw, Search, Square, SquareTerminal, Table2, Trash2, TriangleAlert, Unplug, X } from '@lucide/vue'
import { call, engines } from './bridge'
import type { Credentials, Page, Query, Session, Table } from './bridge'
import Connect from './Connect.vue'
import EditRow from './EditRow.vue'
import Grid from './Grid.vue'
import Sql from './Sql.vue'

type Mutation = 'insert' | 'update' | 'delete'
const session = shallowRef<Session>()
const database = computed(() => session.value?.engine === 'sqlite'
  ? session.value.database.split(/[\\/]/).pop() : session.value?.database)
const endpoint = ref('')
const transaction = ref(false)
const compact = matchMedia('(max-width: 650px)')
const collapsed = ref(compact.matches)
const error = ref('')
const warning = ref('')
const busy = ref('')
const cancelling = ref(false)
const cancellable = ref(false)
const status = ref('')

const tables = shallowRef<Table[]>([])
const search = ref('')
const filtered = computed(() => tables.value.filter(t =>
  (t.schema + '.' + t.name).toLowerCase().includes(search.value.trim().toLowerCase())))
const tab = ref<'sql' | 'data' | 'structure'>('sql')
const target = shallowRef<Table>()
const tableName = computed(() => target.value && [target.value.schema, target.value.name].filter(Boolean).join('.'))
const grid = shallowRef<Page>()
const page = ref(1)
const size = ref(50)
const selected = ref<number>()
const row = computed(() => selected.value === undefined ? undefined : grid.value?.rows[selected.value])
const hasKey = computed(() => row.value && grid.value!.columns.every((c, i) => !c.primaryKey || row.value![i] !== null))
const editable = computed(() => grid.value?.editable && hasKey.value)
const editing = ref<Mutation>()

const sql = ref('')
const executed = ref('')
const result = shallowRef<{ sets: Query[]; elapsed: number; affected: number }>()
const unsent = computed(() => !!sql.value.trim() && sql.value !== executed.value)
const confirm = ref<HTMLDialogElement>()
const intent = ref<'commit' | 'rollback' | 'disconnect'>('disconnect')
const confirmLabel = computed(() => intent.value === 'commit' ? '提交事务' : intent.value === 'rollback' ? '回滚事务' :
  transaction.value ? '回滚并断开' : '断开连接')

watch(() => transaction.value || !!editing.value || unsent.value, dirty => {
  call('host.dirty', { dirty }).catch(e => { error.value = e.message })
})

function clearSession() {
  session.value = undefined
  transaction.value = false
  tables.value = []
  search.value = sql.value = executed.value = ''
  target.value = undefined
  grid.value = undefined
  selected.value = undefined
  editing.value = undefined
  result.value = undefined
  tab.value = 'sql'
}

async function perform(label: string, task: () => Promise<void>, cancel = false) {
  if (busy.value) return
  busy.value = label
  status.value = error.value = warning.value = ''
  cancellable.value = cancel
  try {
    await task()
  } catch (e) {
    error.value = (e as Error).message
    if (session.value) {
      try {
        const state = await call('db.status')
        if (state.connected) transaction.value = state.transaction
        else {
          await call('db.disconnect')
          clearSession()
        }
      } catch (statusError) {
        error.value += '\n' + (statusError as Error).message
      }
    }
  } finally {
    busy.value = ''
    cancellable.value = cancelling.value = false
  }
}

async function cancel() {
  cancelling.value = true
  try {
    const reply = await call('db.cancel')
    if (!reply.cancelled) cancelling.value = false
  } catch (e) {
    error.value = (e as Error).message
    cancelling.value = false
  }
}

function connect(options: Credentials) {
  perform('正在连接', async () => {
    const pending = call('db.connect', options)
    delete options.password
    session.value = await pending
    if (compact.matches) collapsed.value = true
    endpoint.value = options.host ? options.host + ':' + options.port : options.database
    transaction.value = session.value.transaction
    await listTables()
  }, true)
}

async function listTables() {
  busy.value = '读取对象'
  const { tables: entries } = await call('db.tables')
  tables.value = entries
  const current = target.value
  if (!current) return
  target.value = entries.find(t => t.schema === current.schema && t.name === current.name)
  grid.value = selected.value = undefined
  if (!target.value) tab.value = 'sql'
  else if (tab.value !== 'sql') await loadPage(page.value)
}

async function loadPage(number: number) {
  const { schema, name } = target.value!
  page.value = number
  grid.value = selected.value = undefined
  const data = await call('db.rows', { schema, table: name, page: number, pageSize: size.value })
  if (number > 1 && !data.rows.length) {
    await loadPage(1)
    return
  }
  grid.value = data
}

function browse(item: Table, next: 'data' | 'structure' = 'data') {
  if (compact.matches) collapsed.value = true
  const same = item === target.value
  target.value = item
  tab.value = next
  if (!same || !grid.value) refresh(same ? page.value : 1)
}

function refresh(number: number) {
  perform('读取数据', () => loadPage(number), true)
}

function edit(action: Mutation) {
  if (busy.value || !grid.value?.editable || (action !== 'insert' && !editable.value)) return
  error.value = ''
  editing.value = action
}

function save(values: Record<string, string | null>) {
  perform('写入数据', async () => {
    const { schema, name } = target.value!
    const table = { schema, table: name, confirm: true }
    const key = Object.fromEntries(grid.value!.columns.flatMap((c, i) => c.primaryKey && row.value ? [[c.name, row.value[i]]] : []))
    const response = editing.value === 'insert' ? await call('db.insert', { ...table, values }) :
      editing.value === 'update' ? await call('db.update', { ...table, key, values }) :
      await call('db.delete', { ...table, key })
    transaction.value = response.transaction
    editing.value = undefined
    status.value = '影响 ' + response.affected + ' 行'
    await loadPage(page.value)
  })
}

function execute(statement: string, limit: number) {
  perform('执行 SQL', async () => {
    result.value = undefined
    grid.value = selected.value = undefined
    const start = performance.now()
    const response = await call('db.execute', { sql: statement, limit })
    transaction.value = response.transaction
    executed.value = statement
    result.value = { ...response, elapsed: Math.round(performance.now() - start) }
    status.value = 'SQL 已执行'
    warning.value = response.warning ?? ''
    await listTables()
  }, true)
}

function ask(action: 'commit' | 'rollback' | 'disconnect') {
  intent.value = action
  if (action === 'disconnect' && !transaction.value && !unsent.value) finish()
  else confirm.value!.showModal()
}

function begin() {
  perform('开始事务', async () => {
    transaction.value = (await call('db.begin')).transaction
    status.value = '已开始事务'
  })
}

function finish() {
  confirm.value!.close()
  perform(confirmLabel.value, async () => {
    if (transaction.value) {
      const commit = intent.value === 'commit'
      transaction.value = (await call(commit ? 'db.commit' : 'db.rollback')).transaction
      status.value = commit ? '事务已提交' : '事务已回滚'
      result.value = grid.value = undefined
    }
    if (intent.value === 'disconnect') {
      await call('db.disconnect')
      clearSession()
      return
    }
    await listTables()
  })
}

async function switchToSql() {
  tab.value = 'sql'
  await nextTick()
  document.getElementById('sql')!.focus()
}
</script>

<template>
  <Connect v-if="!session" v-model:error="error" :busy="busy" :cancelling="cancelling" @connect="connect" @cancel="cancel" />
  <main v-if="session" class="workspace" :class="{ collapsed }">
    <header class="row gap topbar">
      <button class="icon" title="切换侧栏" aria-label="切换侧栏" @click="collapsed = !collapsed"><PanelLeft /></button>
      <Database class="mark" />
      <div class="grow">
        <strong class="cut" :title="session.database">{{ database }}</strong>
        <small class="cut" :title="endpoint + ' · ' + session.version">{{ engines[session.engine].name }} · {{ endpoint }} · {{ session.version }}</small>
      </div>
      <span class="tx" :class="{ active: transaction }">{{ transaction ? '事务中' : '自动提交' }}</span>
      <template v-if="transaction">
        <button id="commit" :disabled="!!busy" class="primary" @click="ask('commit')"><Check />提交</button>
        <button id="rollback" :disabled="!!busy" @click="ask('rollback')"><RotateCcw />回滚</button>
      </template>
      <button v-else id="begin" :disabled="!!busy" @click="begin"><ListTree />开始事务</button>
      <button id="disconnect" class="plain" :disabled="!!busy" aria-label="断开连接" title="断开连接" @click="ask('disconnect')">
        <Unplug /><span>断开</span>
      </button>
    </header>
    <button v-if="!collapsed" class="scrim" aria-label="收起侧栏" @click="collapsed = true" />
    <aside>
      <div class="row gap search">
        <Search />
        <input v-model="search" aria-label="筛选表和视图" placeholder="搜索表或视图" type="search">
      </div>
      <div class="row gap side-title">
        <span class="grow">表和视图 · {{ filtered.length }}</span>
        <button id="refresh-tables" class="icon small" :disabled="!!busy" title="刷新对象列表" aria-label="刷新对象列表"
                @click="perform('读取对象', listTables, true)"><RefreshCw /></button>
      </div>
      <nav class="object-list scroller">
        <button v-for="t in filtered" :key="JSON.stringify([t.schema, t.name])" class="plain"
                :class="{ selected: target === t && tab !== 'sql' }" :disabled="!!busy"
                :title="t.schema + '.' + t.name" @click="browse(t)">
          <Eye v-if="t.type === 'view'" /><Table2 v-else />
          <span class="cut grow">{{ t.name }}</span>
          <small v-if="t.schema && session.engine !== 'sqlite'" class="cut">{{ t.schema }}</small>
        </button>
        <small v-if="!filtered.length && !busy">{{ search ? '没有匹配的对象' : '暂无表或视图' }}</small>
      </nav>
    </aside>
    <section class="panel">
      <div class="row tabs gap">
        <button class="plain" :aria-pressed="tab === 'sql'" :disabled="!!busy" @click="switchToSql"><SquareTerminal />SQL</button>
        <button id="data" class="plain" :aria-pressed="tab === 'data'" :disabled="!!busy || !target" @click="browse(target!)">
          <Table2 />数据
        </button>
        <button id="structure" class="plain" :aria-pressed="tab === 'structure'" :disabled="!!busy || !target" @click="browse(target!, 'structure')">
          <Columns3 />结构
        </button>
        <span v-if="target && tab !== 'sql'" class="cut grow object-name" :title="tableName">{{ tableName }}</span>
        <button v-if="busy && cancellable" id="cancel" class="end" :disabled="cancelling" title="取消当前操作，已提交的更改将保留" @click="cancel">
          <Square />{{ cancelling ? '取消中' : '取消' }}
        </button>
      </div>
      <div v-if="warning" id="transaction-warning" role="status" class="tx-warning row">
        <TriangleAlert /><span class="grow"><strong>SQL 已执行。</strong>{{ warning }}</span>
        <button aria-label="关闭事务提示" class="icon small" @click="warning = ''"><X /></button>
      </div>
      <div v-if="error && !editing" role="alert" class="alert row">
        <CircleAlert /><span class="grow">{{ error }}</span>
        <button aria-label="关闭错误提示" class="icon small" @click="error = ''"><X /></button>
      </div>
      <Sql v-show="tab === 'sql'" v-model="sql" :transaction="transaction" :result="result" :busy="busy" @execute="execute" />
      <template v-if="tab === 'data'">
        <div class="toolbar row gap">
          <button id="insert" :disabled="!!busy || !grid?.editable" @click="edit('insert')"><Plus />新增</button>
          <button id="update" :disabled="!!busy || !editable" @click="edit('update')"><Pencil />修改</button>
          <button id="delete" :disabled="!!busy || !editable" class="negative" @click="edit('delete')"><Trash2 />删除</button>
          <small v-if="grid && !grid.editable" class="cut">只读 · 视图或缺少可用主键</small>
          <button class="icon end" :disabled="!!busy" title="刷新数据" aria-label="刷新数据" @click="refresh(page)"><RefreshCw /></button>
        </div>
        <Grid v-if="grid" v-model:selected="selected" :columns="grid.columns" :rows="grid.rows" :offset="(page - 1) * size" @edit="edit('update')" />
      </template>
      <div v-if="tab === 'structure' && grid" class="grid structure grow">
        <table>
          <thead><tr><th>字段名</th><th>类型</th><th>允许 NULL</th><th>自动生成</th><th>二进制</th></tr></thead>
          <tbody>
            <tr v-for="c in grid.columns" :key="c.name">
              <td><KeyRound v-if="c.primaryKey" aria-label="主键" />{{ c.name }}</td>
              <td>{{ c.type }}</td><td>{{ c.nullable ? '是' : '否' }}</td>
              <td>{{ c.generated ? '是' : '否' }}</td><td>{{ c.binary ? '是' : '否' }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <footer class="row gap statusbar">
        <small role="status" class="row gap grow">
          <LoaderCircle v-if="busy" class="spin" />
          <span class="cut">{{ busy || status || (transaction ? '事务已开启' : '已连接') }}</span>
        </small>
        <template v-if="tab === 'data' && grid">
          <small>{{ grid.rows.length }} 行</small>
          <select id="page-size" v-model.number="size" aria-label="每页行数" :disabled="!!busy" @change="refresh(1)">
            <option v-for="n in [20, 50, 100, 200]" :key="n" :value="n">{{ n }} 行 / 页</option>
          </select>
          <button id="prev" class="icon small" :disabled="!!busy || page === 1" aria-label="上一页" @click="refresh(page - 1)"><ChevronLeft /></button>
          <small>第 {{ page }} 页</small>
          <button id="next" class="icon small" :disabled="!!busy || !grid.more" aria-label="下一页" @click="refresh(page + 1)"><ChevronRight /></button>
        </template>
      </footer>
    </section>
    <EditRow v-if="editing && grid" :action="editing" :columns="grid.columns" :table="tableName!"
             :row="editing === 'insert' ? undefined : row" :transaction="transaction" :busy="busy" :error="error"
             @close="editing = undefined; error = ''" @save="save" />
    <dialog ref="confirm" class="confirm">
      <h2>{{ confirmLabel }}？</h2>
      <p v-if="intent === 'commit'">提交后，当前事务的更改将写入数据库。</p>
      <p v-else-if="transaction">当前事务中尚未提交的更改将被回滚。</p>
      <p v-if="intent === 'disconnect' && unsent">编辑器中未执行的 SQL 将被丢弃。</p>
      <footer class="row gap">
        <button class="end" autofocus @click="confirm!.close()">取消</button>
        <button id="confirm" :class="intent === 'commit' ? 'primary' : 'danger'" @click="finish">{{ confirmLabel }}</button>
      </footer>
    </dialog>
  </main>
</template>
