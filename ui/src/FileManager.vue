<script setup lang="ts">
import { computed, nextTick, ref } from 'vue'
import { ArrowRightLeft, Cable, ChevronDown, Columns2, HardDrive, Plus, Server, Square, Terminal, X } from '@lucide/vue'
import { connection, current, online } from './bridge'
import { connectFiles, createPair, createPane, place, profileFor } from './files'
import type { Pair, Pane, Side } from './files'
import Files from './Files.vue'
import Activity from './Activity.vue'

defineProps<{visible:boolean; queue:boolean}>()
defineEmits<{select:[id:string, shortcut?:'terminal'|'forward', activate?:boolean];queue:[];files:[]}>()
const tabs = ref<Pair[]>([])
const strip = ref<HTMLElement>()
const active = ref('')
const activity = ref<InstanceType<typeof Activity>>()
const selected = computed(() => tabs.value.find(t=>t.id===active.value))
const host = computed(() => {
  const tab = selected.value
  return tab && profileFor(tab.panes[tab.side])
})

function label(p:Pane) {
  const name = place(p)
  const folder = p.list.path.split(/[\\/]/).at(-1)
  return folder && p.list.path!=='::drives' ? name+' / '+folder : name
}
function tabName(tab:Pair) {
  return tab.dual ? tab.panes.map(label).join(' ⇄ ') : label(tab.panes[tab.side])
}
function scrollTabs(event:WheelEvent) {
  const bar = strip.value
  if (!bar || event.ctrlKey || event.deltaX || bar.scrollWidth<=bar.clientWidth) return
  event.preventDefault()
  bar.scrollLeft += event.deltaY
}
async function pick(id:string) {
  active.value = id
  await nextTick()
  strip.value?.querySelector('.active')?.scrollIntoView({block:'nearest',inline:'nearest'})
}
function add(pair:Pair) {
  tabs.value.push(pair)
  pick(pair.id)
}
function newTab() { add(createPair()) }
function close(pair:Pair) {
  const index = tabs.value.indexOf(pair)
  tabs.value.splice(index,1)
  if (!tabs.value.length) newTab()
  else if (pair.id===active.value) pick(tabs.value[Math.min(index,tabs.value.length-1)].id)
}
function open(id?:string, side?:Side, connect=false) {
  if (!id) {
    if (selected.value) pick(selected.value.id)
    else {
      const profile = current.value
      add(createPair(profile && online(connection(profile.id)) ? profile.id : ''))
    }
    return
  }
  if (side===undefined) {
    const tab = selected.value
    const match = tab?.panes.some(p=>p.profileId===id) ? tab : tabs.value.find(t=>t.panes.some(p=>p.profileId===id))
    if (!match) add(createPair(id))
    else {
      if (match.panes[match.side].profileId!==id) match.side = match.side===0 ? 1 : 0
      if (connect) match.dual = false
      pick(match.id)
    }
  } else {
    const pair = selected.value ?? createPair()
    pair.dual = true
    pair.side = side
    if (pair.panes[side].profileId!==id) pair.panes[side] = createPane(id)
    if (!selected.value) add(pair)
    else pick(pair.id)
  }
  if (connect) connectFiles(id)
}
defineExpose({open})
</script>

<template>
  <section class="workspace file-manager">
    <header v-show="!queue" class="row manager-header">
      <nav ref="strip" class="row file-tabs" aria-label="文件标签" @wheel="scrollTabs">
        <div v-for="tab in tabs" :key="tab.id" class="row" :class="{active:tab.id===active}"
          @auxclick.middle.prevent="close(tab)">
          <button class="plain" :aria-pressed="tab.id===active" @click="pick(tab.id)">
            <component v-if="!tab.dual" :is="tab.panes[tab.side].profileId ? Server : HardDrive"/>
            <template v-for="(pane,index) in tab.panes" :key="pane.id">
              <ArrowRightLeft v-if="tab.dual && index===1"/>
              <span v-if="tab.dual || tab.side===index" class="cut"
                :title="place(pane)+' '+pane.list.path">{{ label(pane) }}</span>
            </template>
          </button>
          <button class="icon small" title="关闭标签，保留连接和传输" aria-label="关闭文件标签" @click="close(tab)"><X/></button>
        </div>
      </nav>
      <label v-if="tabs.length>1" class="icon small tab-picker" title="切换文件标签">
        <ChevronDown/>
        <select aria-label="切换文件标签" :value="active" @change="pick(($event.target as HTMLSelectElement).value)">
          <option v-for="tab in tabs" :key="tab.id" :value="tab.id">{{ tabName(tab) }}</option>
        </select>
      </label>
      <button class="icon small" aria-label="新建文件标签" title="新建本地标签" @click="newTab"><Plus/></button>
      <div class="row end manager-tools">
        <template v-if="host?.kind==='ssh'">
          <button class="plain" aria-label="终端" :title="host.name+' · 终端'" @click="$emit('select',host.id,'terminal',false)"><Terminal/><span>终端</span></button>
          <button class="plain" aria-label="转发" :title="host.name+' · 转发'" @click="$emit('select',host.id,'forward',false)"><Cable/><span>转发</span></button>
        </template>
        <div v-if="selected" class="segmented layout-switch">
          <button aria-label="单栏" title="只显示当前栏" :aria-pressed="!selected.dual" @click="selected.dual=false"><Square/><span>单栏</span></button>
          <button aria-label="双栏" title="同时打开两个位置" :aria-pressed="selected.dual" @click="selected.dual=true"><Columns2/><span>双栏</span></button>
        </div>
      </div>
    </header>
    <Files v-for="tab in tabs" v-show="!queue && tab.id===active" :key="tab.id" :pair="tab" :visible="visible && tab.id===active" @queue="activity?.showTransfers()"/>
    <Activity ref="activity" :full="queue" @select="$emit('select',$event)" @queue="$emit('queue')" @files="$emit('files')"/>
  </section>
</template>
