<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { ArrowRightLeft, Cable, ChevronDown, CircleAlert, CircleCheck, CloudDownload, Database, Download, Ellipsis, FileInput, FolderOpen, ListOrdered, Monitor, Moon, PanelLeft, PanelRight, Plus, Power, Puzzle, Search, Settings2, Sun, Terminal, Unplug, X } from '@lucide/vue'
import { state, current, active, address, connection, notice, online, perform, report, request, start, prompt, activeTransfers } from './bridge'
import type { Profile, Theme } from './bridge'
import { disconnectFiles } from './files'
import type { Side } from './files'
import ProfileActions from './ProfileActions.vue'
import ProfileEditor from './ProfileEditor.vue'
import Preferences from './Preferences.vue'
import Workspace from './Workspace.vue'
import Modal from './Modal.vue'
import FileManager from './FileManager.vue'

const page = ref<'work'|'edit'|'settings'|'files'|'queue'>('work')
const workspaces = ref<InstanceType<typeof Workspace>[]>([])
const manager = ref<InstanceType<typeof FileManager>>()
let beforeSettings:'work'|'files'|'queue' = 'work'
let selecting = ''
const menu = ref<HTMLDivElement>()
const server = ref<Profile>()
const selectedEdit = ref<Profile>()
const editor = ref<InstanceType<typeof ProfileEditor>>()
const search = ref('')
const collapsed = ref(false)
const menuOpen = ref(false)
const startupError = ref('')
const visited = ref(new Set<string>())
const themes: Record<Theme, {icon: typeof Sun; label: string}> = {
  system: {icon: Monitor, label:'跟随系统'}, light: {icon:Sun, label:'浅色'}, dark: {icon:Moon, label:'深色'},
}
const onlineCount = computed(() => state.value?.profiles.filter(p => online(connection(p.id))).length ?? 0)
const shown = computed(() => state.value?.profiles.filter(p =>
  [p.name, address(p), p.kind].some(text => text.toLowerCase().includes(search.value.trim().toLowerCase()))) ?? [])
const loaded = computed(() => state.value?.profiles.filter(p => p.kind==='ssh' && visited.value.has(p.id)) ?? [])
const transferring = computed(() => new Set(activeTransfers.value.flatMap(t => [t.fromProfileId,t.toProfileId])))
const showForm = computed(() => page.value === 'edit' || (page.value === 'work' && !current.value))
watch(() => current.value?.id, id => {
  if (id) visited.value.add(id)
  if (!selecting && (page.value==='work' || page.value==='files')) showProfile()
})
watch(() => state.value?.dark, dark => { document.documentElement.dataset.theme = dark ? 'dark' : 'light' })

async function canLeave() {
  menuOpen.value = false
  return !editor.value || await editor.value.leave()
}
function showFiles(id?:string, side?:Side, connect=false) {
  page.value = 'files'
  if (manager.value) manager.value.open(id,side,connect)
  else nextTick(() => {
    if (page.value==='files') manager.value?.open(id,side,connect)
  })
}
function showProfile() {
  const p = current.value
  if (p && (p.kind!=='ssh' || p.defaultPage==='files')) showFiles(p.id)
  else page.value = 'work'
}
async function select(id: string, shortcut?:'terminal'|'forward', activate=true) {
  if (!await canLeave()) return
  selecting = id
  try {
    if (current.value?.id !== id) await request('profile.select', id)
    if (current.value?.id !== id || selecting!==id) return
    selectedEdit.value = undefined
    if (!shortcut || current.value.kind!=='ssh') return showProfile()
    page.value = 'work'
    await nextTick()
    workspaces.value.find(w => w.profileId===id)?.switchTab(shortcut,activate)
  } catch (error) { report(error as Error) }
  finally { if (selecting===id) selecting='' }
}
async function openPage(target:'files'|'queue', id?:string, side?:Side) {
  if (!await canLeave()) return
  selectedEdit.value = undefined
  if (target==='files') showFiles(id,side,!!id)
  else page.value = 'queue'
}
async function serverMenu(profile:Profile, event:MouseEvent) {
  const trigger = (event.currentTarget as HTMLElement).getBoundingClientRect()
  const x = event.type==='contextmenu' && event.clientX ? event.clientX : trigger.right
  const y = event.type==='contextmenu' && event.clientY ? event.clientY : trigger.top
  server.value = profile
  await nextTick()
  const popup = menu.value!
  popup.style.left = Math.min(x, window.innerWidth-popup.offsetWidth-8)+'px'
  popup.style.top = Math.min(y, window.innerHeight-popup.offsetHeight-8)+'px'
  popup.focus()
}
async function edit(profile?: Profile) {
  if (!profile && showForm.value && !selectedEdit.value) {
    menuOpen.value = false
    editor.value?.focus()
    return
  }
  if (!await canLeave()) return
  selectedEdit.value = profile
  page.value = 'edit'
}
async function settings() {
  if (!await canLeave()) return
  if (page.value==='settings') return home()
  beforeSettings = page.value==='files'||page.value==='queue' ? page.value : 'work'
  selectedEdit.value = undefined
  page.value = 'settings'
}
function home() {
  if (page.value==='settings' && beforeSettings!=='work') page.value = beforeSettings
  else showProfile()
  search.value = ''
  menuOpen.value = false
  selectedEdit.value = undefined
}
async function importProfile() {
  if (!await canLeave()) return
  try {
    await request('profile.import')
    home()
  } catch (error) { report(error as Error) }
}
function status(id: string) {
  const c = connection(id)
  if (c.ssh === 'connecting' || c.files === 'connecting') return '连接中'
  if (c.ssh === 'disconnecting' || c.files === 'disconnecting') return '正在断开'
  if (online(c)) return '已连接'
  if (c.ssh === 'failed' || c.files === 'failed') return '连接失败'
  return '未连接'
}
function toggleBar() {
  if (window.matchMedia('(max-width: 780px)').matches) menuOpen.value = !menuOpen.value
  else collapsed.value = !collapsed.value
}
onMounted(() => start().catch(e => { startupError.value = e.message }))
</script>

<template>
  <div v-if="state" class="shell" :class="{collapsed, 'menu-open': menuOpen}" @keydown.esc="server=undefined">
    <button v-if="menuOpen" class="scrim" aria-label="收起侧栏" @click="menuOpen = false"></button>
    <aside>
      <div class="brand row">
        <svg aria-hidden="true" width="30" height="30" viewBox="0 0 30 30" class="mark">
          <rect width="30" height="30" rx="8" fill="#191b15" />
          <path d="M5.5 10h18l-4-4m5 14h-18l4 4" stroke="#d9fb06" stroke-width="2.2" fill="none" stroke-linejoin="round" stroke-linecap="round" />
        </svg>
        PortBridge
        <button class="icon small mobile-only end" aria-label="关闭侧栏" @click="menuOpen=false"><X/></button>
      </div>
      <nav class="side-tools" aria-label="文件、传输与拓展">
        <button class="plain" :class="{selected:page==='files'}" aria-label="文件管理" @click="openPage('files')"><FolderOpen/>文件管理</button>
        <button class="plain" :class="{selected:page==='queue'}" aria-label="全局传输队列" @click="openPage('queue')">
          <ListOrdered/>传输队列<span v-if="activeTransfers.length" class="end">{{ activeTransfers.length }}</span>
        </button>
        <button v-for="item in state.market.items.filter(i=>i.canOpen)" :key="item.id" class="plain"
          :aria-label="item.name" @click="menuOpen=false; perform('market.open', undefined, {id:item.id})">
          <component :is="item.id==='db' ? Database : Puzzle"/><strong class="cut">{{ item.name }}</strong>
          <span v-if="item.running" class="end">已打开</span>
        </button>
      </nav>
      <label class="search row">
        <Search/><input v-model="search" type="search" placeholder="搜索服务器" aria-label="搜索服务器">
      </label>
      <div class="row side-title">
        <span class="grow">服务器 <span v-if="state.profiles.length">{{ state.profiles.length }}</span></span>
        <button class="icon small" title="导入配置" aria-label="导入配置" @click="importProfile"><FileInput/></button>
        <button class="icon small" title="添加服务器" aria-label="添加服务器" @click="edit()"><Plus/></button>
      </div>
      <nav class="servers grow" aria-label="服务器">
        <div v-for="p in shown" :key="p.id" class="server-item" @contextmenu.prevent="serverMenu(p,$event)">
        <button class="server"
          :class="{selected: p.id === current?.id && page === 'work'}"
          :aria-current="p.id === current?.id && page === 'work' ? 'page' : undefined"
          :title="p.name + ' · ' + address(p) + ' · ' + status(p.id)" @click="select(p.id)">
          <span class="dot" :class="{online:online(connection(p.id)), pending:active(connection(p.id)) && !online(connection(p.id)), failed:status(p.id)==='连接失败'}" :aria-label="status(p.id)" />
          <span class="grow"><strong class="cut">{{ p.name }}</strong><small class="cut">{{ address(p) }}</small></span>
          <ArrowRightLeft v-if="transferring.has(p.id)" aria-label="传输中" />
          <CircleAlert v-else-if="connection(p.id).ssh === 'failed' || connection(p.id).files === 'failed'" class="negative" aria-label="连接异常"/>
        </button>
        <button class="icon small server-more" :aria-label="p.name+' 快捷操作'" title="服务器快捷操作" @click="serverMenu(p,$event)"><Ellipsis/></button>
        </div>
        <p v-if="!shown.length && search" class="side-empty">没有匹配的服务器</p>
        <button v-else-if="!shown.length" class="server selected" @click="edit()"><Plus/>新建连接</button>
      </nav>
      <div class="side-bottom">
        <button class="plain" :class="{selected:page==='settings'}" @click="settings"><Settings2/>应用设置<span v-if="state.updateAvailable" class="end"><CloudDownload/></span></button>
        <div class="row">
          <button class="plain grow" @click="perform('app.hide')"><Download/>收至托盘</button>
          <button class="icon" title="退出 PortBridge" aria-label="退出 PortBridge" @click="perform('app.exit')"><Power/></button>
        </div>
      </div>
    </aside>
    <div v-if="server" ref="menu" tabindex="-1" class="menu server-menu"
      @focusout="!menu?.contains($event.relatedTarget as Node | null) && (server=undefined)" @click="server=undefined">
      <strong class="cut">{{ server.name }}</strong>
      <button v-if="server.kind==='ssh'" @click="select(server.id,'terminal')"><Terminal/>打开终端</button>
      <button title="单栏打开文件" @click="openPage('files',server.id)"><FolderOpen/>打开文件管理</button>
      <button title="在左栏打开" @click="openPage('files',server.id,0)"><PanelLeft/>在左栏打开</button>
      <button title="在右栏打开" @click="openPage('files',server.id,1)"><PanelRight/>在右栏打开</button>
      <button v-if="server.kind==='ssh'" @click="select(server.id,'forward')"><Cable/>查看转发</button>
      <hr>
      <ProfileActions :profile="server" @edit="edit(server)"/>
      <hr>
      <button :disabled="connection(server.id).files!=='online'" @click="disconnectFiles(server.id)"><Unplug/>仅断开文件</button>
      <button :disabled="!active(connection(server.id)) || connection(server.id).busy" @click="perform('profile.disconnect',server.id)"><Power/>断开服务器</button>
    </div>
    <div class="topbar row">
      <button class="icon" title="切换侧栏" aria-label="切换侧栏" @click="toggleBar"><PanelLeft/></button>
      <span class="crumb">PortBridge</span><span class="slash">/</span>
      <span class="grow cut">{{ page === 'files' ? '文件管理' : page === 'queue' ? '传输队列' : page === 'settings' ? '应用设置' : showForm ? selectedEdit ? '编辑服务器' : '新建连接' : current?.name }}</span>
      <span v-if="onlineCount" class="row count"><span class="dot online"/>{{ onlineCount }} 台在线</span>
      <label class="theme-select row" :title="'外观 · '+themes[state.theme].label">
        <component :is="themes[state.theme].icon"/><span>{{ themes[state.theme].label }}</span><ChevronDown/>
        <select aria-label="外观" :value="state.theme" @change="perform('app.theme', undefined, {theme:($event.target as HTMLSelectElement).value})">
          <option v-for="(item,key) in themes" :key="key" :value="key">{{ item.label }}</option>
        </select>
      </label>
    </div>
    <main>
      <ProfileEditor v-if="showForm" :key="selectedEdit?.id ?? 'create'" ref="editor" :profile="selectedEdit" :first="!state.profiles.length"
        @done="home" @import="importProfile"/>
      <Preferences v-if="page==='settings'" :settings="state" @back="home"/>
      <FileManager v-show="page==='files' || page==='queue'" ref="manager" :visible="page==='files'" :queue="page==='queue'"
        @select="select" @queue="openPage('queue')" @files="openPage('files')"/>
      <Workspace v-for="p in loaded" v-show="p.id===current?.id && page==='work'" :key="p.id + p.kind + address(p)"
        ref="workspaces" :visible="p.id===current?.id && page==='work'" :profile="p" :conn="connection(p.id)"
        @edit="edit(p)" @select="select" @files="openPage('files',p.id)"/>
    </main>
    <Modal v-if="prompt" :title="prompt.title" @cancel="prompt.complete(0)">
      <p class="prompt-body">{{ prompt.body }}</p>
      <footer class="actions">
        <button autofocus @click="prompt.complete(0)">取消</button>
        <button v-if="prompt.alternate" @click="prompt.complete(2)">{{ prompt.alternate }}</button>
        <button :class="prompt.danger ? 'danger' : 'primary'" @click="prompt.complete(1)">{{ prompt.accept }}</button>
      </footer>
    </Modal>
    <div v-if="notice" role="status" class="toast" :class="{error:notice.error}">
      <CircleAlert v-if="notice.error"/><CircleCheck v-else/><span class="grow">{{ notice.message }}</span>
      <button aria-label="关闭提示" class="icon small" @click="notice=undefined"><X/></button>
    </div>
  </div>
  <div v-else class="starting"><span class="brand">PortBridge</span>{{ startupError || '正在打开工作区…' }}</div>
</template>
