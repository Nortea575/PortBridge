<script setup lang="ts">
import { computed, ref, shallowRef } from 'vue'
import { ArrowLeft, ArrowLeftRight, ArrowRight, FolderSync } from '@lucide/vue'
import { report, request } from './bridge'
import type { Listing } from './bridge'
import { connected, connectFiles, createPane, isDrives, location, session } from './files'
import type { Location, Pair, Pane, Side } from './files'
import FilePane from './FilePane.vue'
import FileTransfer from './FileTransfer.vue'

const props = defineProps<{pair:Pair; visible:boolean}>()
const emit = defineEmits<{queue:[]}>()
const pair = props.pair
const sides = ['左栏','右栏']
const usable = (p:Pane) => connected(p) && !isDrives(p) && !!p.list.path && !p.pending && !p.unavailable
const ready = computed(() => pair.panes.every(usable))
const transfer = shallowRef<{source:Location; target:Location; sync:boolean; side:Side; sides:string[]}>()
const dragOver = ref<Side>()
const other = (side:Side) => side===0 ? 1 : 0
const canCopy = (side:Side) => ready.value && pair.panes[side].selected.size>0
let choosing = false

function change(side:Side,id:string) {
  pair.panes[side] = createPane(id)
  pair.side = side
  connectFiles(id)
}
function swap() {
  pair.panes.reverse()
  pair.side = other(pair.side)
}
function prepare(side:Side,sync=false) {
  transfer.value = { source:location(pair.panes[side]), target:location(pair.panes[other(side)]), sync, side, sides }
}
async function chooseLocal(pane:Pane, upload:boolean) {
  if (choosing || pair.dual || !pane.profileId || !usable(pane)) return
  const remote = location(pane)
  if (!upload && !remote.entries.length) return
  choosing = true
  try {
    const choice = upload ? await request<Listing|null>('file.pickUpload') :
      {path:await request<string>('file.pickDownload'),entries:[]}
    if (!choice?.path || (upload && !choice.entries.length)) return
    if (!props.visible || pair.panes[pair.side]!==pane || session(pane)!==remote.endpoint.sessionId ||
        !usable(pane) || pane.list.path!==remote.path) return
    const local:Location = {endpoint:{profileId:'',sessionId:''},path:choice.path,entries:choice.entries}
    transfer.value = {
      source:upload ? local : remote, target:upload ? remote : local, side:upload ? 0 : 1,
      sync:false, sides:['本地','远程'],
    }
  } catch (error) { report(error as Error) }
  finally { choosing = false }
}
function drag(event:DragEvent,side:Side) {
  if (!pair.dual || !event.dataTransfer!.types.includes('application/x-portbridge') || !canCopy(other(side))) return
  event.preventDefault()
  event.dataTransfer!.dropEffect='copy'
  dragOver.value=side
}
function drop(event:DragEvent,side:Side) {
  dragOver.value=undefined
  const source = other(side)
  if (pair.dual && canCopy(source) && event.dataTransfer!.getData('application/x-portbridge')===pair.panes[source].id) prepare(source)
}
</script>

<template>
  <section class="files grow" :class="{single:!pair.dual}">
    <div v-if="pair.dual" class="row gap file-tools">
      <div class="segmented pane-switch">
        <button :aria-pressed="pair.side===0" @click="pair.side=0">{{ sides[0] }}</button>
        <button :aria-pressed="pair.side===1" @click="pair.side=1">{{ sides[1] }}</button>
      </div>
      <button class="plain swap-panes" title="交换左右栏" aria-label="交换左右栏" @click="swap"><ArrowLeftRight/><span>交换位置</span></button>
      <div class="row file-actions end">
        <button class="plain" title="同步目录" :disabled="!ready" @click="prepare(pair.side,true)"><FolderSync/>同步到{{ sides[other(pair.side)] }}</button>
        <button :disabled="!canCopy(0)" title="复制到右栏" @click="prepare(0)"><span><span class="copy-label">复制到</span>右栏</span><ArrowRight/></button>
        <button :disabled="!canCopy(1)" title="复制到左栏" @click="prepare(1)"><ArrowLeft/><span><span class="copy-label">复制到</span>左栏</span></button>
      </div>
    </div>
    <div class="file-panes grow" @dragend="dragOver=undefined">
      <FilePane v-for="(p,index) in pair.panes" v-show="pair.dual || pair.side===index" :key="p.id"
        :pane="p" :dual="pair.dual" :label="sides[index]"
        :class="{shown:pair.side===index,hover:dragOver===index}" :visible="visible && (pair.dual || pair.side===index)"
        @upload="chooseLocal(p,true)" @download="chooseLocal(p,false)"
        @focusin="pair.side=index as Side" @pointerdown="pair.side=index as Side" @change="change(index as Side,$event)"
        @dragover="drag($event,index as Side)" @dragleave.self="dragOver=undefined" @drop.prevent="drop($event,index as Side)"/>
    </div>
    <FileTransfer v-if="transfer" v-bind="transfer" @close="transfer=undefined" @queued="transfer=undefined; emit('queue')"/>
  </section>
</template>
