<script setup lang="ts">
import { computed, markRaw, nextTick, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { ArrowLeft, ArrowRight, ArrowUp, ChevronDown, CircleAlert, Download, Eye, EyeOff, FolderOpen, FolderPlus,
  FolderTree, HardDrive, Info, Pencil, RefreshCw, Search, Server, Trash2, Unplug, Upload, X } from '@lucide/vue'
import { address, connection, filesChanged, folderChanges, formatSize, report, request, send, state, statusLabel } from './bridge'
import type { Entry, Listing } from './bridge'
import { connected, connectFiles, disconnectFiles, fileProtocol, isDrives, profileFor, session } from './files'
import type { Pane } from './files'
import { drivesPath, fileTime, fileType, parentPath } from './fileRows'
import DirectoryTree from './DirectoryTree.vue'
import FileGrid from './FileGrid.vue'
import Modal from './Modal.vue'

const props = defineProps<{pane:Pane; label:string; dual:boolean; visible:boolean}>()
const emit = defineEmits<{change:[id:string]; upload:[]; download:[]}>()
const p = props.pane
const id = p.profileId
const remote = !!id
const profile = computed(() => profileFor(p))
const conn = computed(() => connection(id))
const online = computed(() => connected(p))
const drives = computed(() => isDrives(p))
const pending = computed(() => conn.value.files==='connecting' || conn.value.files==='disconnecting')
const writable = computed(() => !drives.value && !!p.list.path && !p.pending && !p.unavailable)
const path = ref('')
const failure = shallowRef<{target:string; step?:number; message:string}>()
const editing = ref<{name:string; old?:string; parent:string; sessionId:string}>()
const editError = ref('')
const saving = ref(false)
const history = ref<string[]>([])
const position = ref(-1)
const query = ref('')
const showHidden = ref(true)
const filter = computed(() => query.value.trim().toLowerCase())
const filtered = computed(() => !!filter.value || !showHidden.value)
const entries = computed(() => !filtered.value ? p.list.entries : p.list.entries.filter(e =>
  (showHidden.value || !e.hidden) && (!filter.value || e.name.toLowerCase().includes(filter.value))))
const errors = computed(() => entries.value.filter(e=>e.error).length)
const menu = ref<HTMLElement>()
const context = shallowRef<{entry?:Entry}>()
const details = shallowRef<Entry>()
const locationInput = ref<HTMLInputElement>()
const searchInput = ref<HTMLInputElement>()
const paneElement = ref<HTMLElement>()
const width = ref(0)
const manualTree = ref<boolean>()
const treeWidth = ref(180)
const overlay = computed(() => width.value < 512)
const showTree = computed(() => manualTree.value ?? (!props.dual && width.value >= 630))
const maxTree = computed(() => Math.max(132,Math.min(380,Math.floor(width.value * (overlay.value ? .8 : .45)))))
const panelWidth = computed(() => Math.min(treeWidth.value,maxTree.value))
const parent = computed(() => p.list.parent || (!p.list.path ? parentPath(failure.value?.target || '',remote) : ''))
let sequence = 0
let requestedRevision: number | undefined

watch(paneElement, (element,_,cleanup) => {
  if (!element) return
  const resize = new ResizeObserver(([entry]) => {
    if (entry.contentRect.width) width.value = entry.contentRect.width
  })
  resize.observe(element)
  cleanup(()=>resize.disconnect())
})
watch(() => props.dual, () => { manualTree.value=undefined })
function setWidth(next:number) { treeWidth.value = Math.max(132,Math.min(next,maxTree.value)) }
function resizeTree(event:PointerEvent) {
  const divider = event.currentTarget as HTMLElement
  if (!divider.hasPointerCapture(event.pointerId)) return
  const bounds = divider.parentElement!.getBoundingClientRect()
  setWidth(event.clientX-bounds.left)
}
function openTree(path:string) {
  if (overlay.value) manualTree.value = false
  load(path)
}
watch(() => !!editing.value, dirty => send('app.dirty',undefined,{dirty}))
onBeforeUnmount(() => {
  sequence++
  if (editing.value) send('app.dirty',undefined,{dirty:false})
})
watch([filter,showHidden], () => { p.selected.clear() })

function displayPath(value:string) { return value===drivesPath ? '此电脑' : value }
function showPath(value:string) {
  path.value = displayPath(value)
  nextTick(() => {
    const input = locationInput.value
    if (input) input.scrollLeft = input.scrollWidth
  })
}
async function load(target:string, step?:number) {
  const seq = ++sequence
  const sid = session(p)
  requestedRevision = folderChanges.get(id)
  p.pending = true
  context.value = undefined
  failure.value = undefined
  try {
    const listing = await request<Listing>('file.list',id,{remote,path:target},sid)
    if (seq!==sequence || sid!==session(p)) return
    if (p.list.path!==listing.path) {
      p.selected.clear()
      query.value = ''
    } else if (p.selected.size) {
      p.selected = new Set(listing.entries.filter(e=>!e.error && p.selected.has(e.path) &&
        (showHidden.value || !e.hidden) && e.name.toLowerCase().includes(filter.value)).map(e=>e.path))
    }
    p.list = markRaw(listing)
    p.unavailable = false
    showPath(listing.path)
    if (step!==undefined) position.value = step
    else if (history.value[position.value]!==listing.path) {
      history.value.splice(position.value+1)
      history.value.push(listing.path)
      position.value = history.value.length-1
    }
  } catch (e) {
    if (seq!==sequence || sid!==session(p)) return
    p.selected.clear()
    p.unavailable = true
    showPath(p.list.path || target)
    failure.value = {target,step,message:(e as Error).message}
  } finally {
    if (seq===sequence) p.pending = false
  }
}
function refresh() {
  return failure.value ? load(failure.value.target,failure.value.step) : load(p.list.path || history.value[position.value] || '')
}
function travel(direction:number) {
  const next = position.value + direction
  if (next>=0 && next<history.value.length) load(history.value[next],next)
}
watch(() => profile.value && profile.value.kind+address(profile.value), () => {
  history.value = []
  position.value = -1
})
watch(() => session(p), () => {
  sequence++
  p.list = {path:'', parent:null, entries:[]}
  p.pending = false
  p.unavailable = false
  p.selected.clear()
  editing.value = details.value = context.value = failure.value = undefined
})
watch([() => props.visible, online, () => session(p)], () => {
  if (!props.visible) context.value = undefined
  else if (online.value && !p.pending) refresh()
}, {immediate:true})
watch([() => folderChanges.get(id), () => p.pending], ([revision, loading]) => {
  if (!loading && revision!==requestedRevision && props.visible && online.value && !failure.value) refresh()
})

function edit(rename:boolean) {
  if (!writable.value || (rename && p.selected.size!==1)) return
  const old = rename ? p.list.entries.find(e => !e.error && p.selected.has(e.path)) : undefined
  if (rename && !old) return
  editing.value = {name:old?.name ?? '', old:old?.path, parent:p.list.path, sessionId:session(p)}
  editError.value = ''
}
async function saveName() {
  if (saving.value || !editing.value) return
  const {name,old,parent,sessionId} = editing.value
  saving.value = true
  try {
    if (old) await request('file.rename',id,{remote,path:old,name},sessionId)
    else await request('file.mkdir',id,{remote,parent,name},sessionId)
    editing.value = undefined
    filesChanged(id)
  } catch (e) { editError.value=(e as Error).message }
  finally { saving.value=false }
}
async function remove() {
  if (!writable.value || !p.selected.size) return
  try {
    await request('file.delete',id,{remote,paths:[...p.selected]},session(p))
    filesChanged(id)
  } catch (e) { report(e as Error,id) }
}
async function showMenu(x:number,y:number,entry?:Entry) {
  context.value = {entry}
  await nextTick()
  const popup = menu.value
  if (!popup) return
  popup.style.left = Math.max(8,Math.min(x,window.innerWidth-popup.offsetWidth-8))+'px'
  popup.style.top = Math.max(8,Math.min(y,window.innerHeight-popup.offsetHeight-8))+'px'
  popup.focus({preventScroll:true})
}
function shortcut(event:KeyboardEvent) {
  if (!online.value || editing.value || details.value || context.value) return
  const key = event.key.toLowerCase()
  if (event.ctrlKey && key==='f') searchInput.value?.select()
  else if (event.ctrlKey && key==='l') locationInput.value?.select()
  else if (event.ctrlKey && event.shiftKey && key==='n') edit(false)
  else if (key==='f5') refresh()
  else if (event.target instanceof HTMLInputElement || event.target instanceof HTMLSelectElement) return
  else if (key==='f2') edit(true)
  else if (key==='delete') remove()
  else if (event.altKey && key==='arrowleft') travel(-1)
  else if (event.altKey && key==='arrowright') travel(1)
  else if ((event.altKey && key==='arrowup' || key==='backspace') && parent.value) load(parent.value)
  else if (key==='escape' && overlay.value) manualTree.value=false
  else return
  event.preventDefault()
}
</script>

<template>
  <div ref="paneElement" class="file-pane" @keydown="shortcut">
    <div class="row pane-tools">
      <Server v-if="remote"/><HardDrive v-else/>
      <label class="row grow location-select" :title="profile ? address(profile) : label">
        <span class="cut">{{ remote ? profile?.name ?? '服务器已移除' : '本地' }}</span>
        <ChevronDown/>
        <select :aria-label="label+'位置'" :value="id" @change="emit('change',($event.target as HTMLSelectElement).value)">
          <option value="">本地</option>
          <option v-if="remote && !profile" :value="id" disabled>服务器已移除</option>
          <option v-for="host in state!.profiles" :key="host.id" :value="host.id">{{ host.name }} · {{ fileProtocol(host) }} · {{ address(host) }}</option>
        </select>
      </label>
      <template v-if="online">
        <button class="icon small" title="目录树" :aria-label="label+'目录树'" :aria-pressed="showTree" @click="manualTree=!showTree"><FolderTree/></button>
        <button class="icon small" :title="showHidden?'不显示隐藏项':'显示隐藏项'" :aria-label="label+'显示隐藏文件'" :aria-pressed="showHidden" @click="showHidden=!showHidden">
          <Eye v-if="showHidden"/><EyeOff v-else/>
        </button>
        <div class="row operations">
          <template v-if="!dual && remote">
            <button class="plain" title="上传文件" aria-label="上传文件" :disabled="!writable" @click="emit('upload')"><Upload/><span>上传</span></button>
            <button class="plain" title="下载所选" aria-label="下载所选" :disabled="!writable||!p.selected.size" @click="emit('download')"><Download/><span>下载</span></button>
          </template>
          <button class="plain" title="新建文件夹" :aria-label="label+'新建文件夹'" :disabled="!writable" @click="edit(false)"><FolderPlus/><span>新建文件夹</span></button>
          <button class="plain" title="重命名" :aria-label="label+'重命名'" :disabled="p.selected.size!==1||!writable" @click="edit(true)"><Pencil/><span>重命名</span></button>
          <button class="plain" title="删除" :aria-label="label+'删除'" :disabled="!p.selected.size||!writable" @click="remove"><Trash2/><span>删除</span></button>
        </div>
        <button v-if="remote" class="icon small" title="仅断开文件" :aria-label="label+'仅断开文件'" @click="disconnectFiles(id)"><Unplug/></button>
      </template>
    </div>
    <section v-if="!online" class="empty-service pane-login grow">
      <div v-if="profile">
        <FolderOpen class="service-symbol"/>
        <h2 class="cut">{{ fileProtocol(profile) }} · {{ statusLabel[conn.files] }}</h2>
        <p class="cut" :title="address(profile)">{{ address(profile) }}</p>
        <button :disabled="pending" class="primary" @click="connectFiles(id)">
          <FolderOpen/>{{ pending ? statusLabel[conn.files] : history.length || conn.files==='failed' ? '重新连接' : '连接' }} {{ fileProtocol(profile) }}
        </button>
      </div>
      <p v-else>从上方选择本地或其他服务器</p>
    </section>
    <template v-else>
      <form class="row pathbar" @submit.prevent="load(path==='此电脑'&&!remote?drivesPath:path)">
        <button type="button" class="icon small" title="后退" aria-label="后退" :disabled="position<=0" @click="travel(-1)"><ArrowLeft/></button>
        <button type="button" class="icon small" title="前进" aria-label="前进" :disabled="position>=history.length-1" @click="travel(1)"><ArrowRight/></button>
        <button type="button" class="icon small" title="上一级" aria-label="上一级" :disabled="!parent" @click="parent && load(parent)"><ArrowUp/></button>
        <button v-if="!remote" type="button" class="icon small" title="此电脑" aria-label="此电脑" @click="load(drivesPath)"><HardDrive/></button>
        <input ref="locationInput" v-model="path" class="grow" :aria-label="label+'路径'" :title="p.list.path" autocomplete="off" spellcheck="false"
          @focus="locationInput?.select()" @keydown.esc="showPath(p.list.path)">
        <button type="button" class="icon small" title="刷新" aria-label="刷新" @click="refresh"><RefreshCw :class="{spin:p.pending}"/></button>
        <label class="file-search">
          <Search/>
          <input ref="searchInput" v-model="query" type="search" :aria-label="label+'搜索当前目录'" title="搜索当前目录"
            :placeholder="width<600?'搜索':'搜索当前目录'" autocomplete="off"
            @keydown.enter.prevent @keydown.esc="query=''">
        </label>
      </form>
      <div v-if="failure" class="file-error row" role="alert">
        <CircleAlert/>
        <span class="grow" :title="failure.message">{{ displayPath(failure.target) }} {{ failure.message }}</span>
        <button class="plain" @click="refresh">重试</button>
        <button v-if="!p.list.path" class="plain" @click="load(remote ? '/' : drivesPath)">{{ remote?'根目录':'此电脑' }}</button>
        <button v-else class="icon small" aria-label="返回当前目录" @click="load(p.list.path)"><X/></button>
      </div>
      <div class="browser grow" :class="{overlay}">
        <div v-if="showTree && overlay" class="tree-scrim" @click="manualTree=false"/>
        <DirectoryTree v-if="showTree" :style="{width:panelWidth+'px'}" :profile-id="id" :session-id="session(p)"
          :list="p.list" :show-hidden="showHidden" :visible="visible" @navigate="openTree"/>
        <div v-if="showTree" class="tree-divider" role="separator" aria-label="目录树宽度" aria-orientation="vertical" tabindex="0"
          :style="{left:panelWidth+'px'}" :aria-valuemin="132" :aria-valuemax="maxTree" :aria-valuenow="panelWidth"
          @pointerdown.prevent="($event.currentTarget as HTMLElement).setPointerCapture($event.pointerId)" @pointermove="resizeTree"
          @keydown.left.prevent="setWidth(panelWidth-12)" @keydown.right.prevent="setWidth(panelWidth+12)" @dblclick="setWidth(180)"/>
        <FileGrid :pane="p" :entries="entries" :dual="dual" :metadata="profile?.kind==='ssh'" :filter="filter" :show-hidden="showHidden"
          @open="load" @context="showMenu"/>
      </div>
      <div class="row file-info">
        <span class="grow cut">
          <template v-if="p.pending">正在读取…</template>
          <template v-else-if="p.unavailable">读取失败</template>
          <template v-else>{{ entries.length }}<template v-if="filtered"> / {{ p.list.entries.length }}</template> 项</template>
          <template v-if="p.selected.size"> · 选中 {{ p.selected.size }} 项</template>
          <span v-if="errors" class="negative"> · {{ errors }} 项不可用</span>
        </span>
        <span v-if="profile" class="row" :title="address(profile)"><span class="dot online"/>{{ fileProtocol(profile) }}</span>
      </div>
    </template>
    <Teleport to="body">
      <div v-if="context" ref="menu" class="menu file-context" tabindex="-1" @keydown.esc="context=undefined"
        @focusout="!menu?.contains($event.relatedTarget as Node | null) && (context=undefined)" @click="context=undefined">
        <button v-if="context.entry?.isDirectory && !context.entry.error" @click="load(context.entry.path)"><FolderOpen/>打开</button>
        <template v-if="!dual && remote">
          <button :disabled="!writable" @click="emit('upload')"><Upload/>上传文件</button>
          <button :disabled="!writable || !p.selected.size" @click="emit('download')"><Download/>下载所选</button>
        </template>
        <button :disabled="!writable" @click="edit(false)"><FolderPlus/>新建文件夹</button>
        <button v-if="context.entry" :disabled="!writable || p.selected.size!==1" @click="edit(true)"><Pencil/>重命名</button>
        <button v-if="context.entry" :disabled="!writable || !p.selected.size" @click="remove"><Trash2/>删除</button>
        <button @click="refresh"><RefreshCw/>刷新</button>
        <button v-if="context.entry" @click="details=context.entry"><Info/>属性</button>
      </div>
    </Teleport>
    <Modal v-if="details" title="属性" @cancel="details=undefined">
      <dl class="file-details">
        <dt>名称</dt><dd>{{ details.name }}</dd>
        <dt>类型</dt><dd>{{ fileType(details,drives) }}</dd>
        <template v-if="details.error"><dt>原因</dt><dd class="negative">{{ details.error }}</dd></template>
        <template v-else>
          <dt>路径</dt><dd>{{ details.path }}</dd>
          <dt>大小</dt><dd>{{ details.isDirectory || details.size<0 ? '—' : formatSize(details.size) }}</dd>
          <dt>修改时间</dt><dd>{{ fileTime(details) }}</dd>
          <template v-if="details.permissions"><dt>权限</dt><dd>{{ details.permissions }}</dd></template>
          <template v-if="details.owner"><dt>所有者</dt><dd>{{ details.owner }}</dd></template>
        </template>
      </dl>
    </Modal>
    <Modal v-if="editing" :title="label+(editing.old?'重命名':'新建文件夹')" @cancel="!saving && (editing=undefined)">
      <form @submit.prevent="saveName">
        <p class="file-path">{{ editing.parent }}</p>
        <label class="field">名称<input v-model="editing.name" autofocus required autocomplete="off" spellcheck="false" @focus="($event.target as HTMLInputElement).select()"></label>
        <p v-if="editError" class="form-error">{{ editError }}</p>
        <footer class="actions"><button type="button" :disabled="saving" @click="editing=undefined">取消</button><button class="primary" :disabled="saving">确认</button></footer>
      </form>
    </Modal>
  </div>
</template>

<style scoped>
.file-pane { overflow:hidden }
.file-pane .pane-tools { gap:3px }
.pane-tools .icon[aria-pressed=true] { color:var(--accent-text); background:var(--accent-soft) }
.operations { gap:2px; padding:0 5px; border-inline-start:1px solid var(--line); margin-left:5px }
.operations button.plain { min-height:28px; padding:0 8px; gap:6px; font-size:13px; color:var(--ink) }
.operations button svg { width:15px; height:15px }
.operations button[title=删除]:enabled:hover { color:var(--danger) }
.file-pane .pathbar { margin:0 0 8px }
.pathbar .file-search { flex:0 0 clamp(100px,23%,212px); position:relative }
.file-search svg { color:var(--muted); position:absolute; top:8px; left:8px; width:14px; height:14px; pointer-events:none }
.file-search input { padding-left:28px }
.file-error { flex:none; margin:0 0 4px; gap:6px }
.file-error span { max-height:3em; overflow:auto }
.file-error .plain { min-height:26px }
.browser { position:relative; display:flex; border-top:1px solid var(--subtle); overflow:hidden }
.tree-divider {
  position:absolute; width:7px; height:100%; margin-left:-3px; cursor:col-resize; z-index:2;
  touch-action:none; display:flex; justify-content:center; outline:none
}
.tree-divider::after { content:""; width:1px; background:var(--line) }
.tree-divider:is(:hover,:active,:focus-visible)::after { background:var(--focus); width:2px }
.overlay .directory-tree { position:absolute; z-index:1; inset:0 auto 0 0 }
.tree-scrim { position:absolute; z-index:1; inset:0; background:rgb(12 15 8 / .12) }
.file-context { position:fixed; z-index:16; max-height:calc(100dvh - 16px); overflow:auto; outline:none; right:auto }
.file-details { display:grid; gap:12px; grid-template-columns:72px 1fr; font-size:13px; user-select:text }
.file-details dt { color:var(--muted) }
.file-details dd { margin:0; overflow-wrap:anywhere }
@container (max-width:660px) {
  .operations button.plain { padding:0; width:27px; min-height:27px; color:var(--muted) }
  .operations button.plain span { display:none }
  .operations { gap:1px; padding:0 2px }
}
@container (max-width:440px) {
  .file-pane .pane-tools { gap:1px }
  .pathbar .file-search { flex-basis:84px }
  .file-search input { padding-left:24px }
  .pathbar .icon.small { width:23px }
  .pane-tools .location-select { padding-inline:1px }
  .operations { padding:0; border:none; margin:0 }
}
@container (max-width:340px) {
  .pathbar .file-search { flex-basis:32px }
  .file-search input::placeholder { color:transparent }
  .file-search:focus-within { flex-basis:100% }
  .pathbar:has(.file-search:focus-within) > :not(.file-search) { display:none }
  .file-search:focus-within input::placeholder { color:var(--muted) }
  .pane-tools .icon.small,.operations button.plain { width:24px }
}
@media (max-height:480px) {
  .file-pane .pathbar { margin-bottom:4px }
  .file-pane .pathbar input { height:27px }
}
</style>
