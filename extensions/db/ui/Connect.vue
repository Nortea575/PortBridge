<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { ArrowRight, Database, FilePlus2, FolderOpen, KeyRound, LoaderCircle, RefreshCw, Square, X } from '@lucide/vue'
import { call, engines, setTheme } from './bridge'
import type { Credentials, Engine, Forward } from './bridge'

defineProps<{ busy: string; cancelling: boolean }>()
const emit = defineEmits<{ connect: [options: Credentials]; cancel: [] }>()
const error = defineModel<string>('error', { required: true })
const engine = ref<Engine>('mysql')
const forwards = ref<Forward[]>([])
const forward = ref<Forward>()
const host = ref('127.0.0.1')
const port = ref(engines.mysql.port)
const database = ref('')
const user = ref('')
const password = ref<HTMLInputElement>()
const tls = ref<Credentials['tls']>('verify')
const windowsAuth = ref(false)
const create = ref(false)
const choosing = ref(false)
const sqlite = computed(() => engine.value === 'sqlite')
const integrated = computed(() => engine.value === 'sqlserver' && windowsAuth.value)

function changeEngine(value: Engine) {
  if (value === engine.value) return
  if (password.value) password.value.value = ''
  engine.value = value
  port.value = engines[value].port
  tls.value = 'verify'
  forward.value = undefined
  create.value = false
  database.value = user.value = error.value = ''
}

async function context() {
  try {
    const info = await call('host.context')
    setTheme(info.dark)
    forwards.value = info.forwards
    forward.value = info.forwards.find(f => f.host === forward.value?.host && f.port === forward.value.port)
  } catch (e) { error.value = (e as Error).message }
}
onMounted(context)

async function pickFile(newFile: boolean) {
  choosing.value = true
  error.value = ''
  try {
    const path = await call(newFile ? 'host.saveFile' : 'host.openFile')
    if (path) {
      create.value = newFile
      database.value = path
    }
  } catch (e) { error.value = (e as Error).message }
  finally { choosing.value = false }
}

function connect() {
  const options: Credentials = { engine: engine.value, database: database.value.trim() }
  if (sqlite.value) options.create = create.value
  else {
    options.host = forward.value?.host ?? host.value.trim()
    options.port = forward.value?.port ?? port.value
    options.tls = tls.value
    options.windowsAuth = integrated.value
    if (!integrated.value) {
      options.user = user.value.trim()
      options.password = password.value!.value
      password.value!.value = ''
    }
  }
  emit('connect', options)
}
</script>

<template>
  <main class="login scroller">
    <form class="connect" autocomplete="off" @submit.prevent="connect">
      <header class="row">
        <div class="logo"><Database /></div>
        <div>
          <h1>连接数据库</h1>
          <small>PortBridge &nbsp;/&nbsp; DB 管理</small>
        </div>
      </header>
      <fieldset :disabled="!!busy || choosing">
        <div class="engines" aria-label="数据库类型">
          <button v-for="(db, key) in engines" :id="'engine-' + key" :key="key" type="button"
                  :aria-pressed="engine === key" @click="changeEngine(key)">{{ db.name }}</button>
        </div>
        <div v-if="sqlite" class="fields local">
          <label class="span" for="database">SQLite 数据库文件</label>
          <div class="row gap span">
            <input id="database" v-model="database" required spellcheck="false" placeholder="选择已有文件或新建数据库">
            <button id="open-file" type="button" @click="pickFile(false)"><FolderOpen />打开</button>
            <button id="new-file" type="button" @click="pickFile(true)"><FilePlus2 />新建</button>
          </div>
          <label class="span row gap">
            <input v-model="create" type="checkbox">新建数据库（不覆盖已有文件）
          </label>
        </div>
        <div v-else class="fields">
          <div class="span">
            <label for="forward">连接方式</label>
            <div class="row gap">
              <select id="forward" v-model="forward">
                <option :value="undefined">直接连接</option>
                <option v-if="!forwards.length" disabled>暂无可用的 SSH 转发</option>
                <option v-for="f in forwards" :key="f.name + f.host + f.port" :value="f">
                  SSH 转发 · {{ f.name }} · {{ f.host }}:{{ f.port }}
                </option>
              </select>
              <button type="button" class="icon" title="刷新当前 SSH 转发" aria-label="刷新当前 SSH 转发" @click="context"><RefreshCw /></button>
            </div>
          </div>
          <div class="row gap span">
            <label class="grow">主机
              <input v-if="forward" :value="forward.host" disabled>
              <input v-else id="host" v-model="host" required spellcheck="false" placeholder="主机名或 IP 地址">
            </label>
            <label class="port">端口
              <input v-if="forward" :value="forward.port" disabled>
              <input v-else id="port" v-model.number="port" type="number" min="1" max="65535" required>
            </label>
          </div>
          <label>数据库
            <input id="database" v-model="database" required spellcheck="false" placeholder="数据库名">
          </label>
          <label>TLS 加密
            <select id="tls" v-model="tls">
              <option value="verify">加密并验证证书</option>
              <option value="require">加密，不验证证书</option>
              <option value="off">{{ engine === 'sqlserver' ? '不强制加密' : '关闭 TLS' }}</option>
            </select>
          </label>
          <label v-if="engine === 'sqlserver'" class="span row gap">
            <input id="windows-auth" v-model="windowsAuth" type="checkbox">使用 Windows 身份验证
          </label>
          <template v-if="!integrated">
            <label>用户名
              <input id="user" v-model="user" required spellcheck="false" autocomplete="off" placeholder="数据库用户">
            </label>
            <label>密码
              <input id="password" ref="password" type="password" autocomplete="new-password" placeholder="仅用于本次连接">
            </label>
          </template>
        </div>
      </fieldset>
      <div v-if="error" role="alert" class="alert row">
        <span class="grow">{{ error }}</span>
        <button type="button" aria-label="关闭错误提示" class="icon small" @click="error = ''"><X /></button>
      </div>
      <footer class="row gap">
        <small v-if="!sqlite" class="row gap"><KeyRound />密码不会保存在本机</small>
        <button v-if="busy" id="cancel" type="button" :disabled="cancelling" class="end" @click="emit('cancel')"><Square />取消</button>
        <button id="connect" class="primary" :class="{ end: !busy }" :disabled="!!busy || choosing" type="submit">
          <LoaderCircle v-if="busy" class="spin" />{{ busy || (sqlite && create ? '新建并连接' : '连接') }}<ArrowRight v-if="!busy" />
        </button>
      </footer>
    </form>
  </main>
</template>
