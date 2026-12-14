<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { ArrowLeft, ArrowRight, ArrowUp, ChevronDown, File, Folder, FolderOpen, FolderPlus, HardDrive, Link2, Pencil, RefreshCw, Server, Trash2, Unplug } from '@lucide/vue'
import { address, connection, filesChanged, folderChanges, formatSize, report, request, send, state, statusLabel } from './bridge'
import type { Entry, Listing } from './bridge'
import { connected, connectFiles, disconnectFiles, fileProtocol, isDrives, profileFor, session } from './files'
import type { Pane } from './files'
import Modal from './Modal.vue'

const props = defineProps<{pane:Pane; label:string; fixed:boolean; visible:boolean}>()
const emit = defineEmits<{change:[id:string]}>()
const p = props.pane
const id = p.profileId
const remote = !!id
const profile = computed(() => profileFor(p))
const conn = computed(() => connection(id))
const online = computed(() => connected(p))
const drives = computed(() => isDrives(p))
const path = ref('')
const pending = computed(() => conn.value.files==='connecting' || conn.value.files==='disconnecting')
const error = ref('')
const editing = ref<{name:string; old?:string; parent:string; sessionId:string}>()
const editError = ref('')
const saving = ref(false)
const history = ref<string[]>([])
const position = ref(-1)
let sequence = 0
let requestedRevision: number | undefined
let anchor = -1
const time = new Intl.DateTimeFormat('zh-CN',{year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit', hour12:false})
watch(() => !!editing.value, dirty => send('app.dirty',undefined,{dirty}))
onBeforeUnmount(() => { if (editing.value) send('app.dirty',undefined,{dirty:false}) })

async function load(target:string, step?:number) {
  const seq = ++sequence
  const sid = session(p)
  requestedRevision = folderChanges.get(id)
  p.pending = true
  error.value = ''
  try {
    const response = await request<Listing>('file.list',id,{remote,path:target},sid)
    if (seq!==sequence || sid!==session(p)) return
    if (p.list.path!==response.path) p.selected.clear()
    else p.selected = new Set(response.entries.map(e=>e.path).filter(value=>p.selected.has(value)))
    anchor = -1
    p.list = response
    path.value = drives.value ? '此电脑' : response.path
    if (step!==undefined) position.value = step
    else if (history.value[position.value]!==response.path) {
      history.value.splice(position.value+1)
      history.value.push(response.path)
      position.value = history.value.length-1
    }
  } catch (e) {
    if (seq===sequence) error.value = (e as Error).message
  } finally {
    if (seq===sequence) p.pending = false
  }
}
function refresh() { return load(p.list.path) }
watch(() => profile.value && profile.value.kind+address(profile.value), () => {
  history.value = []
  position.value = -1
})
watch(() => session(p), () => {
  sequence++
  p.list = {path:'', parent:null, entries:[]}
  p.pending = false
  p.selected.clear()
  editing.value = undefined
  error.value = ''
})
watch([() => props.visible, online, () => session(p)], () => {
  if (props.visible && online.value && !p.pending) load(p.list.path || history.value[position.value] || '')
}, {immediate:true})
watch([() => folderChanges.get(id), () => p.pending], ([revision, loading]) => {
  if (!loading && revision!==requestedRevision && props.visible && online.value) refresh()
})

function choose(e:Entry, i:number, event:MouseEvent) {
  if (event.shiftKey && anchor>=0) {
    for (const item of p.list.entries.slice(Math.min(i,anchor),Math.max(i,anchor)+1)) p.selected.add(item.path)
  } else {
    if (event.ctrlKey || event.metaKey || event.target instanceof HTMLInputElement) {
      if (p.selected.has(e.path)) p.selected.delete(e.path)
      else p.selected.add(e.path)
    } else p.selected = new Set([e.path])
    anchor = i
  }
}
function selectAll() {
  if (p.selected.size===p.list.entries.length) p.selected.clear()
  else p.selected = new Set(p.list.entries.map(e=>e.path))
}
function edit(rename:boolean) {
  const old = rename ? p.list.entries.find(e => p.selected.has(e.path)) : undefined
  editing.value = {name:old?.name ?? '', old:old?.path, parent:p.list.path, sessionId:session(p)}
  editError.value = ''
}
async function saveName() {
  const {name,old,parent,sessionId} = editing.value!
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
  try {
    await request('file.delete',id,{remote,paths:[...p.selected]},session(p))
    filesChanged(id)
  } catch (e) { report(e as Error,id) }
}
function drag(event:DragEvent, entry:Entry) {
  if (!p.selected.has(entry.path)) p.selected = new Set([entry.path])
  event.dataTransfer!.setData('application/x-portbridge',p.id)
  event.dataTransfer!.effectAllowed='copy'
}
</script>

<template>
  <div class="file-pane">
    <div class="row pane-tools">
      <Server v-if="remote"/><HardDrive v-else/>
      <strong v-if="fixed" class="grow cut">{{ remote?'远程':'本地' }}</strong>
      <label v-else class="row grow location-select" :title="profile ? address(profile) : label">
        <span class="cut">{{ remote ? profile?.name ?? '服务器已移除' : '本地' }}</span>
        <ChevronDown/>
        <select :aria-label="label+'位置'" :value="id" @change="emit('change',($event.target as HTMLSelectElement).value)">
          <option value="">本地</option>
          <option v-if="remote && !profile" :value="id" disabled>服务器已移除</option>
          <option v-for="host in state!.profiles" :key="host.id" :value="host.id">{{ host.name }} · {{ fileProtocol(host) }} · {{ address(host) }}</option>
        </select>
      </label>
      <template v-if="online">
        <button class="icon small" title="新建文件夹" :aria-label="label+'新建文件夹'" :disabled="drives||!p.list.path||p.pending" @click="edit(false)"><FolderPlus/></button>
        <button class="icon small" title="重命名" :aria-label="label+'重命名'" :disabled="p.selected.size!==1||drives||p.pending" @click="edit(true)"><Pencil/></button>
        <button class="icon small" title="删除" :aria-label="label+'删除'" :disabled="!p.selected.size||drives||p.pending" @click="remove"><Trash2/></button>
        <button v-if="remote" class="icon small" title="仅断开文件" :aria-label="label+'仅断开文件'" @click="disconnectFiles(id)"><Unplug/></button>
      </template>
    </div>
    <section v-if="!online" class="empty-service pane-login grow">
      <div v-if="profile">
        <FolderOpen class="service-symbol"/>
        <h2 class="cut">{{ fileProtocol(profile) }} · {{ statusLabel[conn.files] }}</h2>
        <p class="cut" :title="address(profile)">{{ address(profile) }}</p>
        <button :disabled="pending" class="primary" @click="connectFiles(id)"><FolderOpen/>连接 {{ fileProtocol(profile) }}</button>
      </div>
      <p v-else>从上方选择本地或其他服务器</p>
    </section>
    <template v-else>
      <form class="row pathbar" @submit.prevent="load(path==='此电脑'&&!remote?'::drives':path)">
        <button type="button" class="icon small" title="后退" aria-label="后退" :disabled="position<=0" @click="load(history[position-1],position-1)"><ArrowLeft/></button>
        <button type="button" class="icon small" title="前进" aria-label="前进" :disabled="position>=history.length-1" @click="load(history[position+1],position+1)"><ArrowRight/></button>
        <button type="button" class="icon small" title="上一级" aria-label="上一级" :disabled="!p.list.parent" @click="load(p.list.parent!)"><ArrowUp/></button>
        <button v-if="!remote" type="button" class="icon small" title="此电脑" aria-label="此电脑" @click="load('::drives')"><HardDrive/></button>
        <input v-model="path" :aria-label="label+'路径'" :title="p.list.path" autocomplete="off" spellcheck="false" @focus="($event.target as HTMLInputElement).select()">
        <button type="button" class="icon small" title="刷新" aria-label="刷新" @click="refresh"><RefreshCw :class="{spin:p.pending}"/></button>
      </form>
      <div class="file-grid file-label">
        <input type="checkbox" aria-label="全选" :checked="!!p.selected.size && p.selected.size===p.list.entries.length" :indeterminate="p.selected.size>0 && p.selected.size<p.list.entries.length" @change="selectAll">
        <span>名称</span><span>大小</span><time>修改日期</time>
      </div>
      <div v-if="error" class="file-error" role="alert">{{ error }}<button class="plain" @click="refresh">刷新</button></div>
      <div :key="p.list.path" class="scroller grow file-list" @keydown.ctrl.a.prevent="selectAll">
        <div v-for="(entry,i) in p.list.entries" :key="entry.path" class="file-grid file-row" tabindex="0"
          :class="{selected:p.selected.has(entry.path)}" :draggable="!drives"
          @click="choose(entry,i,$event)" @dblclick="entry.isDirectory && load(entry.path)"
          @keydown.enter.prevent="entry.isDirectory && load(entry.path)"
          @keydown.space.self.prevent="p.selected.has(entry.path)?p.selected.delete(entry.path):p.selected.add(entry.path)"
          @dragstart="drag($event,entry)">
          <input type="checkbox" :aria-label="'选择 '+entry.name" :checked="p.selected.has(entry.path)">
          <span class="row name" :title="entry.name">
            <Link2 v-if="entry.isLink"/><HardDrive v-else-if="drives"/><Folder v-else-if="entry.isDirectory"/><File v-else/>
            <span class="cut">{{ entry.name }}</span>
          </span>
          <span class="size">{{ entry.isDirectory ? '—' : formatSize(entry.size) }}</span>
          <time>{{ entry.modified ? time.format(new Date(entry.modified)) : '—' }}</time>
        </div>
        <p v-if="!p.list.entries.length && !error" class="empty-line">{{ p.pending?'正在读取…':'文件夹为空' }}</p>
      </div>
      <div class="row file-info">
        <span class="grow cut">{{ p.list.entries.length }} 项<template v-if="p.selected.size"> · 选中 {{ p.selected.size }} 项</template></span>
        <span v-if="profile" class="row" :title="address(profile)"><span class="dot online"/>{{ fileProtocol(profile) }}</span>
      </div>
    </template>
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
