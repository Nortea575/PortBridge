<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { ArrowLeft, ArrowLeftRight, ArrowRight, Columns2, FolderOpen, FolderSync, Square } from '@lucide/vue'
import { address, connection } from './bridge'
import type { Profile } from './bridge'
import { connected, connectFiles, createPane, fileProtocol, isDrives, location } from './files'
import type { Location, Pair, Side } from './files'
import FilePane from './FilePane.vue'
import FileTransfer from './FileTransfer.vue'

const props = defineProps<{profile?:Profile; pair:Pair; visible:boolean}>()
const emit = defineEmits<{queue:[]}>()
const pair = props.pair
const fixed = props.profile
const sides = fixed ? ['本地','远程'] : ['左栏','右栏']
const conn = computed(() => connection(fixed?.id ?? ''))
const online = computed(() => conn.value.files==='online')
const pending = computed(() => conn.value.files==='connecting' || conn.value.files==='disconnecting')
const ready = computed(() => pair.panes.every(p=>connected(p) && !isDrives(p) && !!p.list.path && !p.pending))
const transfer = shallowRef<{source:Location; target:Location; sync:boolean; side:Side}>()
const dragOver = ref<Side>()
const other = (side:Side) => side===0 ? 1 : 0
const canCopy = (side:Side) => ready.value && pair.panes[side].selected.size>0

if (fixed) watch(() => conn.value.fileId, () => {
  pair.panes = [createPane(''),createPane(fixed.id)]
  transfer.value = undefined
})
defineExpose({activate: () => connectFiles(fixed!.id)})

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
  transfer.value = { source:location(pair.panes[side]), target:location(pair.panes[other(side)]), sync, side }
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
  <section v-if="fixed && !online" class="empty-service grow">
    <div>
      <FolderOpen class="service-symbol"/>
      <h2>{{ pending ? '正在连接文件服务' : fileProtocol(fixed)+' 文件管理' }}</h2>
      <p class="cut">{{ address(fixed) }}</p>
      <button class="primary" :disabled="pending" @click="connectFiles(fixed.id)"><FolderOpen/>浏览文件</button>
    </div>
  </section>
  <section v-else class="files grow" :class="{single:!pair.dual}">
    <div class="row gap file-tools">
      <div v-if="!fixed" class="segmented layout-switch">
        <button aria-label="单栏" title="只显示当前栏" :aria-pressed="!pair.dual" @click="pair.dual=false"><Square/><span>单栏</span></button>
        <button aria-label="双栏" title="同时打开两个位置" :aria-pressed="pair.dual" @click="pair.dual=true"><Columns2/><span>双栏</span></button>
      </div>
      <div v-if="pair.dual" class="segmented pane-switch">
        <button :aria-pressed="pair.side===0" @click="pair.side=0">{{ sides[0] }}</button>
        <button :aria-pressed="pair.side===1" @click="pair.side=1">{{ sides[1] }}</button>
      </div>
      <h2 v-if="fixed" class="grow file-title">{{ fileProtocol(fixed) }} 文件管理</h2>
      <button v-if="!fixed && pair.dual" class="icon" title="交换左右栏" aria-label="交换左右栏" @click="swap"><ArrowLeftRight/></button>
      <div v-if="pair.dual" class="row file-actions end">
        <button class="plain" title="同步目录" :disabled="!ready" @click="prepare(pair.side,true)"><FolderSync/>同步到{{ sides[other(pair.side)] }}</button>
        <button :disabled="!canCopy(0)" :title="fixed?'本地 → 远程':'复制到右栏'" @click="prepare(0)"><span v-if="fixed">上传</span><span v-else><span class="copy-label">复制到</span>右栏</span><ArrowRight/></button>
        <button :disabled="!canCopy(1)" :title="fixed?'远程 → 本地':'复制到左栏'" @click="prepare(1)"><ArrowLeft/><span v-if="fixed">下载</span><span v-else><span class="copy-label">复制到</span>左栏</span></button>
      </div>
    </div>
    <div class="file-panes grow" @dragend="dragOver=undefined">
      <FilePane v-for="(p,index) in pair.panes" v-show="pair.dual || pair.side===index" :key="p.id"
        :pane="p" :fixed="!!fixed" :label="sides[index]"
        :class="{shown:pair.side===index,hover:dragOver===index}" :visible="visible && (pair.dual || pair.side===index)"
        @focusin="pair.side=index as Side" @pointerdown="pair.side=index as Side" @change="change(index as Side,$event)"
        @dragover="drag($event,index as Side)" @dragleave.self="dragOver=undefined" @drop.prevent="drop($event,index as Side)"/>
    </div>
    <FileTransfer v-if="transfer" v-bind="transfer" :sides="sides" @close="transfer=undefined" @queued="transfer=undefined; emit('queue')"/>
  </section>
</template>
