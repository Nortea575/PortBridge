<script setup lang="ts">
import { nextTick, ref } from 'vue'
import { ArrowRightLeft, FolderOpen, ListOrdered, Plus, X } from '@lucide/vue'
import { current } from './bridge'
import { connectFiles, createPair, createPane, place } from './files'
import type { Pair, Pane, Side } from './files'
import Files from './Files.vue'
import Activity from './Activity.vue'

defineProps<{visible:boolean}>()
defineEmits<{select:[id:string];queue:[]}>()
const tabs = ref<Pair[]>([])
const strip = ref<HTMLElement>()
const active = ref('')
const activity = ref<InstanceType<typeof Activity>>()

function label(p:Pane) {
  const name = place(p)
  const folder = p.list.path.split(/[\\/]/).at(-1)
  return folder && p.list.path!=='::drives' ? name+' / '+folder : name
}
async function pick(id:string) {
  active.value = id
  await nextTick()
  strip.value!.querySelector('.active')!.scrollIntoView({block:'nearest',inline:'nearest'})
}
function add(pair:Pair) {
  tabs.value.push(pair)
  pick(pair.id)
}
function newTab() { add(createPair('', current.value?.id ?? '')) }
function close(pair:Pair) {
  const index = tabs.value.indexOf(pair)
  tabs.value.splice(index,1)
  if (!tabs.value.length) newTab()
  else if (pair.id===active.value) pick(tabs.value[Math.min(index,tabs.value.length-1)].id)
}
function open(id?:string, side?:Side) {
  if (!id) {
    if (!tabs.value.length) newTab()
    return
  }
  const pair = tabs.value.find(t=>t.id===active.value)
  if (side===undefined) add(createPair(id,'',false))
  else if (!pair) {
    const next = createPair(side===0?id:'',side===1?id:'')
    next.side = side
    add(next)
  } else {
    pair.dual = true
    pair.side = side
    if (pair.panes[side].profileId!==id) pair.panes[side] = createPane(id)
  }
  connectFiles(id)
}
defineExpose({open})
</script>

<template>
  <section class="workspace file-manager">
    <header class="row manager-header">
      <nav ref="strip" class="row file-tabs" aria-label="文件标签">
        <div v-for="tab in tabs" :key="tab.id" class="row" :class="{active:tab.id===active}"
          @auxclick.middle.prevent="close(tab)">
          <button class="plain" :aria-pressed="tab.id===active" @click="pick(tab.id)">
            <FolderOpen v-if="!tab.dual"/>
            <template v-for="(pane,index) in tab.panes" :key="pane.id">
              <ArrowRightLeft v-if="tab.dual && index===1"/>
              <span v-if="tab.dual || tab.side===index" class="cut"
                :title="place(pane)+' '+pane.list.path">{{ label(pane) }}</span>
            </template>
          </button>
          <button class="icon small" title="关闭标签，保留连接和传输" aria-label="关闭文件标签" @click="close(tab)"><X/></button>
        </div>
      </nav>
      <button class="icon" aria-label="新建文件标签" title="新建文件标签" @click="newTab"><Plus/></button>
      <button class="icon end" aria-label="查看全部任务" title="查看全部任务" @click="$emit('queue')"><ListOrdered/></button>
    </header>
    <Files v-for="tab in tabs" v-show="tab.id===active" :key="tab.id" :pair="tab" :visible="visible && tab.id===active" @queue="activity?.showTransfers()"/>
    <Activity ref="activity" @select="$emit('select',$event)"/>
  </section>
</template>
