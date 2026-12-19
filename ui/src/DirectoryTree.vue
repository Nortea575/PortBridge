<script setup lang="ts">
import { computed, nextTick, reactive, shallowReactive, watch } from 'vue'
import { ChevronRight, CircleAlert, Folder, FolderOpen, HardDrive, LoaderCircle, Monitor, Server } from '@lucide/vue'
import type { Entry, Listing } from './bridge'
import { folderChanges, request } from './bridge'
import { drivesPath, parentPath, useRows } from './fileRows'

const props = defineProps<{
  profileId:string
  sessionId:string
  list:Listing
  showHidden:boolean
  visible:boolean
}>()
const emit = defineEmits<{navigate:[path:string]}>()
const remote = !!props.profileId
const root = remote ? '/' : drivesPath
const expanded = reactive(new Set<string>([root]))
type Directory = Pick<Entry,'path'|'name'|'hidden'>
type Node = Directory & {depth:number; current:boolean; expandable:boolean; error?:string; loading?:boolean}
type Branch = {children?:Directory[]; error?:string}
const branches = shallowReactive(new Map<string,Branch>())

function directories(list:Listing) {
  return list.entries
    .filter(e => e.isDirectory && !e.error)
    .map(({path,name,hidden})=>({path,name,hidden}))
}

// Keep the current path reachable when an account may read a subdirectory but not its parent.
const lineage = computed(() => {
  const path = new Map<string,Directory>()
  let child = props.list.path
  while (child && child !== root) {
    const parent = parentPath(child,remote)
    const name = parent === drivesPath ? child : child.slice(child.lastIndexOf(remote ? '/' : '\\') + 1)
    path.set(parent,{path:child,name})
    child = parent
  }
  return path
})
const nodes = computed(() => {
  const result:Node[] = []
  function visit(entry:Directory, depth:number) {
    const { path } = entry
    const branch = branches.get(path)
    const child = lineage.value.get(path)
    const visible = (item:Directory) => props.showHidden || !item.hidden || item.path === child?.path
    const children = branch?.children?.filter(visible) ?? []
    if (child && !children.some(item=>item.path === child.path)) children.push(child)
    result.push({...entry,depth,current:path === props.list.path,
      expandable:!branch?.children || !!children.length,
      error:branch?.error,loading:!!branch && !branch.children && !branch.error})
    if (expanded.has(path)) for (const item of children) visit(item,depth + 1)
  }
  visit({path:root,name:remote ? '/' : '此电脑'},0)
  return result
})
const {viewport, windowed, measure, reveal} = useRows(nodes,30)

async function fetchBranch(path:string) {
  if (branches.has(path) || !props.visible) return
  const ticket:Branch = {}
  branches.set(path,ticket)
  try {
    const result = await request<Listing>('file.list',props.profileId,{remote,path},props.sessionId)
    if (branches.get(path) === ticket) branches.set(path,{children:directories(result)})
  } catch (e) {
    if (branches.get(path) === ticket) branches.set(path,{error:(e as Error).message})
  }
}
function expand(path:string) {
  if (branches.get(path)?.error) branches.delete(path)
  else if (expanded.delete(path)) return
  expanded.add(path)
  fetchBranch(path)
}
function open(path:string) {
  expanded.add(path)
  emit('navigate',path)
}
function revealPath() {
  if (viewport.value && props.visible) reveal(nodes.value.findIndex(row => row.current))
}
watch(() => props.sessionId, () => {
  branches.clear()
  expanded.clear()
})
watch(() => folderChanges.get(props.profileId), () => {
  branches.clear()
  expanded.clear()
})
watch([() => props.list, () => props.visible], ([list, visible], old) => {
  if (!visible || !list.path) return
  branches.set(list.path,{children:directories(list)})
  const moved = list.path !== old[0]?.path || !old[1] || !expanded.size
  if (!moved) return
  expanded.add(list.path)
  for (const ancestor of lineage.value.keys()) {
    expanded.add(ancestor)
    fetchBranch(ancestor)
  }
  nextTick(revealPath)
}, {immediate:true})
watch(() => nodes.value.findIndex(row=>row.current), () => nextTick(revealPath))
</script>

<template>
  <section class="directory-tree" aria-label="目录树">
    <h3>目录树</h3>
    <div ref="viewport" class="scroller grow" @scroll="measure">
      <div :style="windowed.style">
        <div v-for="node in windowed.rows" :key="node.path" class="row branch"
          :class="{current:node.current}" :style="{'--indent':node.depth * 14+'px'}">
          <button type="button" class="icon small tree-expander" :class="{expanded:expanded.has(node.path)}"
            :disabled="!node.expandable" :aria-expanded="node.expandable && expanded.has(node.path)"
            :aria-label="(node.error?'重试':expanded.has(node.path)?'折叠':'展开')+' '+node.name"
            :title="node.error ? node.error+'，点击重试' : undefined" @click="expand(node.path)">
            <LoaderCircle v-if="node.loading" class="spin"/>
            <CircleAlert v-else-if="node.error" class="negative"/>
            <ChevronRight v-else-if="node.expandable" class="arrow"/>
          </button>
          <button type="button" class="plain tree-node grow" :data-path="node.path"
            :title="node.path===drivesPath?'此电脑':node.path" :aria-current="node.current?'location':undefined"
            @click="open(node.path)">
            <Monitor v-if="node.path===drivesPath"/>
            <HardDrive v-else-if="!remote && node.depth===1"/>
            <Server v-else-if="node.path==='/'"/>
            <FolderOpen v-else-if="node.current"/><Folder v-else/>
            <span class="cut">{{ node.name }}</span>
          </button>
        </div>
      </div>
    </div>
  </section>
</template>

<style scoped>
.directory-tree {
  flex:none; display:flex; flex-direction:column; background:var(--panel); min-height:0
}
h3 {
  font-size:12px; font-weight:550; line-height:32px; height:33px; padding-left:9px;
  border-bottom:1px solid var(--line); color:var(--muted); flex:none
}
.scroller { padding-top:4px; scrollbar-gutter:auto }
.branch {
  height:var(--pitch); border-radius:6px; margin-right:4px;
  padding-left:clamp(0px,var(--indent),100% - 106px)
}
.branch:hover { background:var(--surface) }
.branch.current { background:var(--accent-soft) }
.branch .tree-expander { width:20px; min-height:24px; border-radius:5px }
.tree-expander.expanded .arrow { transform:rotate(90deg) }
.branch .tree-node {
  flex:1; min-height:26px; padding:0 3px 0 1px; justify-content:flex-start;
  color:var(--ink); font-weight:450; font-size:13px; gap:6px
}
.branch .tree-node:hover { background:none; border-color:transparent }
.branch .tree-node svg { width:15px; height:15px; color:var(--muted) }
.branch.current .tree-node { color:var(--accent-text); font-weight:600 }
.branch.current .tree-node svg { color:inherit }
</style>
