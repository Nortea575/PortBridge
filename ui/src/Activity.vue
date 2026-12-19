<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { ArrowRight, ArrowRightLeft, ChevronDown, ChevronUp, FolderOpen, ListFilter, Maximize2, Pause, Play, Plug, RotateCcw, ScrollText, X } from '@lucide/vue'
import { connection, formatSize, logs, perform, running, state, transfers } from './bridge'
import { connectFiles } from './files'
import type { Profile, Transfer } from './bridge'

const props = defineProps<{profile?:Profile; full?:boolean}>()
defineEmits<{select: [id:string];files:[];queue:[]}>()
const mode = ref<'logs'|'tasks'|null>(null)
const all = ref(!props.profile)
const filter = ref<'all'|'pending'|'finished'>('all')
const pending = ref(new Set<string>())
const matches = (id:string) => all.value || props.profile?.id===id
const names = computed(() => new Map(state.value!.profiles.map(p => [p.id,p.name])))
const label = (id:string) => id ? names.value.get(id) ?? '服务器已移除' : '本地'
const list = computed(() => Array.from(transfers.values()).filter(t=>matches(t.fromProfileId) || matches(t.toProfileId)).reverse())
const visible = computed(() => !props.full || filter.value==='all' ? list.value :
  list.value.filter(t=>(filter.value==='pending')===unfinished(t)))
const events = computed(() => logs.filter(log => !log.profileId || matches(log.profileId)))
const unfinished = (t:Transfer) => running(t) || t.status==='paused' || t.status==='failed'
const working = computed(() => list.value.filter(running))
const progress = computed(() => {
  const tasks = working.value
  const bytes = tasks.reduce((sum,t)=>sum+t.bytes,0)
  const total = tasks.every(t=>t.total>0) ? tasks.reduce((sum,t)=>sum+t.total,0) : 0
  return { bytes, total, percent:total ? Math.min(100,Math.floor(100*bytes/total)) : null }
})
const labels = {queued:'等待中', running:'传输中', paused:'已暂停', completed:'已完成', failed:'失败', cancelled:'已取消', skipped:'已跳过'}
const filters = {all:'全部', pending:'未完成', finished:'已结束'}
const action = (t:Transfer) => t.mode==='sync' ? '同步' : t.mode==='direct' ? '直传' :
  t.fromProfileId && t.toProfileId ? '中转' : t.fromProfileId ? '下载' : t.toProfileId ? '上传' : '复制'
function eta(seconds:number) {
  const total = Math.ceil(seconds)
  if (total>=3600) return Math.floor(total/3600)+' 小时 '+Math.floor((total%3600)/60)+' 分'
  if (total>=60) return Math.floor(total/60)+' 分 '+total%60+' 秒'
  return total+' 秒'
}
function reconnect(t:Transfer) {
  return Array.from(new Set([t.fromProfileId,t.toProfileId])).filter(id=>id && names.value.has(id) && connection(id).files!=='online')
}
function toggle(type:'tasks'|'logs') { mode.value = mode.value===type ? null : type }
async function job(command:'retry'|'cancel'|'pause'|'resume',task:Transfer) {
  pending.value.add(task.id)
  await perform('file.'+command,undefined,{transferId:task.id})
  pending.value.delete(task.id)
}
const compact = window.matchMedia('(max-height:500px)')
function resize() {
  if (compact.matches) mode.value = null
}
if (!props.profile) {
  compact.addEventListener('change',resize)
  onBeforeUnmount(() => compact.removeEventListener('change',resize))
}
defineExpose({showTransfers:() => {
  if (!compact.matches) mode.value='tasks'
  filter.value='all'
}})
</script>

<template>
  <div :class="full ? 'queue-page workspace' : ['activity',{expanded:mode}]">
    <header v-if="full" class="workspace-header">
      <h1 class="grow">传输队列</h1>
      <button @click="$emit('files')"><FolderOpen/>返回文件管理</button>
    </header>
    <div class="row" :class="full ? 'queue-filter' : 'activity-header'">
      <div v-if="full" class="segmented">
        <button v-for="(text,key) in filters" :key="key" :aria-pressed="filter===key" @click="filter=key">{{ text }}</button>
      </div>
      <template v-else>
        <button class="plain" :aria-expanded="mode==='tasks'" @click="toggle('tasks')"><ArrowRightLeft/>传输队列<span v-if="working.length">{{ working.length }}</span></button>
        <button class="plain" :aria-expanded="mode==='logs'" @click="toggle('logs')"><ScrollText/>事件记录</button>
      </template>
      <div v-if="working.length" class="row transfer-summary end">
        <small v-if="full">{{ working.length }} 项传输中</small>
        <progress v-if="progress.total" aria-label="当前任务总进度" :value="progress.bytes" :max="progress.total"/>
        <small>{{ progress.percent===null ? formatSize(progress.bytes) : progress.percent+'%' }}</small>
      </div>
      <small v-else-if="full" class="end">共 {{ visible.length }} 项</small>
      <small v-else-if="!mode" class="cut grow latest">{{ events[0]?.message }}</small>
      <template v-if="!full">
        <button v-if="profile && mode" class="plain end" @click="all=!all"><ListFilter/>{{ all ? '全部服务器' : '当前服务器' }}</button>
        <button v-if="!profile" class="icon small end" aria-label="查看全部任务" title="最大化传输队列" @click="$emit('queue')"><Maximize2/></button>
        <button class="icon small" :aria-label="mode?'收起':working.length?'展开传输队列':'展开事件记录'"
          @click="mode = mode ? null : working.length ? 'tasks' : 'logs'"><ChevronDown v-if="mode"/><ChevronUp v-else/></button>
      </template>
    </div>
    <div v-if="full || mode==='tasks'" class="activity-body scroller">
      <p v-if="!visible.length" class="empty-line">{{ list.length?'此分类下没有任务':'暂无传输任务' }}</p>
      <div v-for="t in visible" :key="t.id" class="row gap activity-row transfer-row">
        <div class="grow task-main">
          <div class="row gap direction">
            <span class="kind">{{ action(t) }}</span>
            <strong class="cut" :title="label(t.fromProfileId)">{{ label(t.fromProfileId) }}</strong>
            <ArrowRight/>
            <strong class="cut" :title="label(t.toProfileId)">{{ label(t.toProfileId) }}</strong>
          </div>
          <div class="task-path cut" :title="t.source+' → '+t.destination">{{ t.source }} → {{ t.destination }}</div>
          <progress v-if="t.status==='running' || t.status==='paused'" :max="t.total || 1" :value="t.total ? t.bytes : undefined"/>
          <div v-if="t.error" class="task-error">{{ t.error }}</div>
          <template v-if="!running(t) && (t.canResume || (t.mode==='relay' && ['failed','cancelled'].includes(t.status)))">
            <button v-for="id in reconnect(t)" :key="id" class="plain reconnect" :disabled="connection(id).files==='connecting'" @click="connectFiles(id)"><Plug/>重新连接 {{ label(id) }}</button>
          </template>
          <small v-else-if="t.mode!=='relay' && (t.status==='failed' || t.status==='cancelled')">请在文件管理中重新预览后再试。</small>
        </div>
        <div class="task-stats">
          <span :class="{positive:t.status==='completed',negative:t.status==='failed'}">{{ labels[t.status] }}</span>
          <span>{{ formatSize(t.bytes) }}<template v-if="t.total"> / {{ formatSize(t.total) }}</template></span>
          <small v-if="t.status==='running' && t.speed>0">{{ formatSize(t.speed) }}/s<template v-if="t.eta!=null"> · 剩余 {{ eta(t.eta) }}</template></small>
        </div>
        <div class="row task-action">
          <button v-if="running(t) && t.mode!=='direct'" class="icon small" title="暂停传输" aria-label="暂停传输"
            :disabled="pending.has(t.id)" @click="job('pause',t)"><Pause/></button>
          <button v-else-if="t.canResume && !running(t)" class="icon small" title="恢复传输" aria-label="恢复传输"
            :disabled="pending.has(t.id) || reconnect(t).length>0" @click="job('resume',t)"><Play/></button>
          <button v-else-if="t.mode==='relay' && (t.status==='failed' || t.status==='cancelled')" class="icon small" title="重试" aria-label="重试"
            :disabled="pending.has(t.id) || reconnect(t).length>0" @click="job('retry',t)"><RotateCcw/></button>
          <button v-if="running(t) || t.status==='paused' || t.canResume" class="icon small" title="取消传输" aria-label="取消传输"
            :disabled="pending.has(t.id) || (t.canResume && !!t.toProfileId && connection(t.toProfileId).files!=='online')" @click="job('cancel',t)"><X/></button>
        </div>
      </div>
    </div>
    <div v-else-if="mode==='logs'" class="activity-body scroller">
      <p v-if="!events.length" class="empty-line">暂无事件记录</p>
      <div v-for="(log,i) in events" :key="i" class="row gap activity-row">
        <button v-if="all && names.has(log.profileId)" class="plain task-host" @click="$emit('select', log.profileId)"><span class="cut">{{ names.get(log.profileId) }}</span></button>
        <span class="grow">{{ log.message }}</span>
      </div>
    </div>
  </div>
</template>
