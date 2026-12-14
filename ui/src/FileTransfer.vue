<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { ArrowDown, ArrowLeftRight, FolderSync, Plug, ScanSearch, Server } from '@lucide/vue'
import { address, connection, filesChanged, formatSize, notify, perform, request } from './bridge'
import Modal from './Modal.vue'
import type { Location, Side } from './files'

type Mode = 'relay' | 'direct' | 'sync'
type Action = 'mkdir' | 'add' | 'update' | 'skip' | 'conflict'
type Preview = {token:string; message:string; items:{action:Action; path:string; size:number}[]}
const props = defineProps<{source:Location; target:Location; sync:boolean; side:Side; sides:string[]}>()
const emit = defineEmits<{close:[];queued:[]}>()
const mode = ref<Mode>(props.sync ? 'sync' : 'relay')
const conflict = ref<'skip'|'rename'|'overwrite'>('skip')
const reversed = ref(false)
const source = computed(() => reversed.value ? props.target : props.source)
const target = computed(() => reversed.value ? props.source : props.target)
const left = computed(() => (props.side===0)!==reversed.value)
const destinationLabel = computed(() => props.sides[left.value ? 1 : 0])
const ssh = computed(() => connection(source.value.endpoint.profileId))
const profileName = (loc:Location) => loc.profile ? loc.profile.name+' · '+address(loc.profile) : '本地'
const bothRemote = computed(() => source.value.profile && target.value.profile)
const stale = computed(() => [source.value,target.value].some(({endpoint:e}) =>
  e.profileId && (connection(e.profileId).fileId!==e.sessionId || connection(e.profileId).files!=='online')))
const directLimit = computed(() => {
  const {entries,profile} = source.value
  if (profile?.kind!=='ssh' || target.value.profile?.kind!=='ssh' || profile.id===target.value.profile.id)
    return '直传需要两台不同的 SFTP 服务器。'
  if (entries.length!==1 || entries[0].isDirectory || entries[0].isLink)
    return '直传仅支持单个普通文件。'
  return ''
})
const title = computed(() => {
  if (mode.value==='direct') return '服务器直传'
  if (mode.value==='sync') return '单向增量同步'
  if (bothRemote.value) return '服务器间复制'
  return source.value.profile ? '下载到本地' : target.value.profile ? '上传到远程' : '本地复制'
})
const labels = {mkdir:'新建目录', add:'新增', update:'覆盖', skip:'跳过', conflict:'冲突，跳过'}
const preview = ref<Preview>()
const changes = computed(() => preview.value?.items.filter(i=>i.action!=='skip' && i.action!=='conflict') ?? [])
const updates = computed(() => changes.value.filter(i=>i.action==='update').length)
const overwrite = ref(false)
const busy = ref<'preview'|'connect'|'apply'|''>('')
const error = ref('')
onBeforeUnmount(() => {
  if (busy.value==='preview' || (preview.value && !busy.value)) perform('sync.cancel')
})
function reset() {
  if (preview.value && !busy.value) perform('sync.cancel')
  error.value=''
  preview.value=undefined
  overwrite.value=false
}
async function connect() {
  busy.value='connect'
  try {
    await request('ssh.connect',source.value.endpoint.profileId)
    error.value=''
  } catch(e) { error.value=(e as Error).message }
  finally { busy.value='' }
}
async function submit() {
  if (busy.value || stale.value) return
  const from = source.value.endpoint
  const to = target.value.endpoint
  const destination = target.value.path
  busy.value='apply'
  error.value=''
  try {
    if (mode.value==='relay') {
      const sources = source.value.entries.map(e=>e.path)
      await request('file.copy',undefined,{from,to,sources,destination,conflict:conflict.value})
    } else if (!preview.value) {
      const direct = mode.value==='direct'
      busy.value='preview'
      preview.value = await request<Preview>(mode.value+'.preview',undefined,{
        from,to,destination,source:direct ? source.value.entries[0].path : source.value.path,
        sshSessionId:direct ? ssh.value.sshId : undefined,
      })
      return
    } else {
      if (!changes.value.length || (updates.value && !overwrite.value)) return
      await request(mode.value+'.apply',undefined,{token:preview.value.token})
      const applied = changes.value
      preview.value = undefined
      if (props.sync && applied.some(item=>item.action==='mkdir')) {
        filesChanged(to.profileId)
        if (applied.every(item=>item.action==='mkdir')) {
          notify('同步完成，已新建 '+applied.length+' 个目录')
          emit('close')
          return
        }
      }
    }
    emit('queued')
  } catch (e) {
    reset()
    error.value=(e as Error).message
  } finally { busy.value='' }
}
</script>

<template>
  <Modal :title="title" class="file-confirm" @cancel="busy!=='apply' && emit('close')">
    <form @submit.prevent="submit">
      <div class="row gap">
        <small class="grow">来源 · {{ sides[left?0:1] }}</small>
        <button v-if="sync && !preview" type="button" class="plain reverse" :disabled="!!busy" @click="reversed=!reversed;reset()"><ArrowLeftRight/>交换方向</button>
      </div>
      <strong class="review-path">{{ profileName(source) }}</strong>
      <p v-if="sync" class="review-path muted">{{ source.path }}</p>
      <div v-else class="source-list"><p v-for="e in source.entries" :key="e.path">{{ e.path }}</p></div>
      <div class="row gap transfer-target"><ArrowDown class="muted"/><small>目标 · {{ destinationLabel }}</small></div>
      <strong class="review-path">{{ profileName(target) }}</strong>
      <p class="review-path muted">{{ target.path }}</p>
      <div class="review-options">
        <template v-if="!preview">
          <template v-if="bothRemote && !sync">
            <div class="segmented routing">
              <button type="button" :disabled="!!busy" :aria-pressed="mode==='relay'" @click="mode='relay';reset()">本机中转</button>
              <button type="button" :disabled="!!busy || !!directLimit" :aria-pressed="mode==='direct'" @click="mode='direct';reset()"><Server/>服务器直传</button>
            </div>
            <p v-if="directLimit" class="hint">{{ directLimit }}</p>
          </template>
          <label v-if="mode==='relay'" class="field">目标已存在时
            <select v-model="conflict" :disabled="!!busy"><option value="skip">跳过同名文件</option><option value="rename">保留两份，自动重命名</option><option value="overwrite">覆盖同名文件</option></select>
          </label>
          <template v-else-if="mode==='direct'">
            <p class="review-note">源服务器需要能通过 SSH 访问目标，已信任目标主机且配置了免交互认证。只复制单个文件，遇到同名文件会停止。失败后不会改用本机中转。</p>
            <button v-if="ssh.ssh!=='online'" type="button" :disabled="!!busy || ssh.ssh==='connecting' || stale" @click="connect"><Plug/>连接源服务器 SSH</button>
          </template>
          <p v-else class="review-note">比较当前两个目录及子目录中的全部文件，按大小和修改时间判断变更。缺少时间的文件按更新处理。保留目标独有的文件。</p>
        </template>
        <template v-else>
          <p class="review-note">{{ preview.message }}</p>
          <div class="row gap review-summary"><FolderSync/><strong>将写入 {{ changes.length }} 项</strong><small>跳过 {{ preview.items.length-changes.length }} 项</small></div>
          <div v-if="preview.items.length" class="scroller preview-list">
            <div v-for="item in preview.items" :key="item.path" class="row gap">
              <span :class="{negative:item.action==='update' || item.action==='conflict', muted:item.action==='skip'}">{{ labels[item.action] }}</span>
              <span class="grow">{{ item.path }}</span>
              <small v-if="item.action!=='mkdir'">{{ formatSize(item.size) }}</small>
            </div>
          </div>
          <label v-if="updates" class="row gap consent"><input v-model="overwrite" type="checkbox" required>确认覆盖目标中的 {{ updates }} 个文件</label>
        </template>
      </div>
      <p v-if="stale || error" class="form-error" role="alert">{{ stale?'文件连接已变化，请关闭窗口，重新连接后再试。':error }}</p>
      <footer class="actions">
        <button type="button" :disabled="busy==='apply'" @click="emit('close')">取消</button>
        <button v-if="preview" type="button" :disabled="!!busy" @click="reset">返回</button>
        <button v-if="mode==='relay'" :class="conflict==='overwrite'?'danger':'primary'" :disabled="!!busy || stale">
          {{ bothRemote?'开始复制':source.profile?'开始下载':target.profile?'开始上传':'开始复制' }}
        </button>
        <button v-else-if="!preview" class="primary" :disabled="!!busy || stale || (mode==='direct' && ssh.ssh!=='online')">
          <ScanSearch/>{{ busy==='preview'?'正在检查…':sync?'预览同步':'预览直传' }}
        </button>
        <button v-else :class="updates?'danger':'primary'" :disabled="!!busy || stale || !changes.length || (!!updates && !overwrite)">{{ sync?'确认同步到'+destinationLabel:'确认直传' }}</button>
      </footer>
    </form>
  </Modal>
</template>
