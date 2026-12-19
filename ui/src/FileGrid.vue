<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { ArrowDown, ArrowUp, CircleAlert, File, FileArchive, FileCode, FileImage, FileText, Folder, HardDrive, Link2 } from '@lucide/vue'
import { formatSize } from './bridge'
import type { Entry } from './bridge'
import { isDrives } from './files'
import type { Pane } from './files'
import { fileTime, fileType, useRows } from './fileRows'

const props = defineProps<{pane:Pane; entries:Entry[]; dual:boolean; metadata:boolean; filter:string; showHidden:boolean}>()
const emit = defineEmits<{open:[path:string]; context:[x:number,y:number,entry?:Entry]}>()
const p = props.pane
const drives = computed(() => isDrives(p))
const blocked = computed(() => p.pending || p.unavailable)
const labels = {name:'名称',type:'类型',size:'大小',modified:'修改时间',permissions:'权限',owner:'所有者'}
type Column = keyof typeof labels
const column = ref<Column>('name')
const ascending = ref(true)
const collator = new Intl.Collator('zh-CN',{numeric:true,sensitivity:'base'})
function field(entry:Entry) {
  if (column.value === 'type') return fileType(entry,drives.value)
  return entry[column.value] ?? ''
}
const ordered = computed(() => {
  const direction = ascending.value ? 1 : -1
  return [...props.entries].sort((a,b) => {
    if (a.isDirectory !== b.isDirectory) return a.isDirectory ? -1 : 1
    const delta = column.value==='size' ? a.size - b.size : collator.compare(String(field(a)),String(field(b)))
    return delta * direction || collator.compare(a.name,b.name)
  })
})
const eligible = computed(() => props.entries.filter(entry=>!entry.error))
function icon(entry:Entry) {
  if (entry.error) return CircleAlert
  if (drives.value) return HardDrive
  if (entry.isLink) return Link2
  if (entry.isDirectory) return Folder
  if (/\.(zip|gz|bz2|xz|rar|7z|tar)$/i.test(entry.name)) return FileArchive
  if (/\.(jpe?g|png|webp|avif|svg|gif|bmp)$/i.test(entry.name)) return FileImage
  if (/\.(html?|js|ts|css|php|py|sh|cs|c|cpp|json|xml|go|rs)$/i.test(entry.name)) return FileCode
  if (/\.(txt|md|log|ini|conf|csv|pdf|docx?)$/i.test(entry.name)) return FileText
  return File
}
function describe(entry:Entry) {
  return [entry.name,entry.error || fileType(entry,drives.value),fileTime(entry),
    entry.permissions,entry.owner && '所有者 '+entry.owner].filter(Boolean).join(' · ')
}

const pitch = 33
const {viewport, measure, windowed, reveal, rowsPerPage} = useRows(ordered,pitch)
const cursor = ref(-1)
let anchor = -1
function sortBy(key:Column) {
  ascending.value = column.value === key ? !ascending.value : true
  column.value = key
  reveal(0)
}
watch([() => p.list.path,() => props.filter,() => props.showHidden], () => {
  if (viewport.value) viewport.value.scrollTop = 0
  measure()
})
watch(ordered, () => {
  anchor = cursor.value = -1
  stopBox()
})
function range(first:number, last:number, base?:Set<string>) {
  const paths = new Set(base)
  const rows = ordered.value
  for (let i = Math.max(0,Math.min(first,last)); i <= Math.min(rows.length - 1,Math.max(first,last)); i++)
    if (!rows[i].error) paths.add(rows[i].path)
  p.selected = paths
}
function choose(i:number, shift:boolean, toggle:boolean) {
  const entry = ordered.value[i]
  if (!entry || blocked.value) return
  if (entry.error) {
    if (!toggle && !shift) p.selected.clear()
    return
  }
  cursor.value = i
  if (shift && anchor>=0) range(anchor,i,toggle ? p.selected : undefined)
  else {
    if (toggle) {
      if (!p.selected.delete(entry.path)) p.selected.add(entry.path)
    } else p.selected = new Set([entry.path])
    anchor = i
  }
}
function click(event:MouseEvent, i:number) {
  if (marquee && event.detail) return
  viewport.value?.focus({preventScroll:true})
  choose(i,event.shiftKey,event.ctrlKey || event.metaKey || event.target instanceof HTMLInputElement)
}
function selectAll(toggle=false) {
  if (blocked.value) return
  if (toggle && p.selected.size === eligible.value.length) p.selected.clear()
  else p.selected = new Set(eligible.value.map(entry=>entry.path))
}
function enter(entry?:Entry, event?:MouseEvent) {
  if (event?.target instanceof HTMLInputElement) return
  if (entry?.isDirectory && !entry.error && !p.pending) emit('open',entry.path)
}
function menu(x:number, y:number, i=-1) {
  if (p.pending) return
  const entry = ordered.value[i]
  if (!entry || entry.error) p.selected.clear()
  else if (!p.selected.has(entry.path)) choose(i,false,false)
  emit('context',x,y,entry)
}
function keydown(event:KeyboardEvent) {
  const size = ordered.value.length
  if (event.altKey || !size) return
  const current = cursor.value
  const ctrl = event.ctrlKey || event.metaKey
  switch (event.key) {
    case 'Enter': enter(ordered.value[current]); break
    case ' ': choose(current,event.shiftKey,true); break
    case 'Escape': p.selected.clear(); break
    case 'a': case 'A':
      if (!ctrl) return
      selectAll()
      break
    case 'ArrowUp': case 'ArrowDown': case 'PageUp': case 'PageDown': case 'Home': case 'End': {
      const step = event.key.startsWith('Page') ? rowsPerPage.value : 1
      const next = event.key==='Home' ? 0 : event.key==='End' ? size-1 :
        current < 0 ? 0 : current + (event.key.endsWith('Up') ? -step : step)
      cursor.value = Math.min(size-1,Math.max(next,0))
      reveal(cursor.value)
      if (!ctrl) choose(cursor.value,event.shiftKey,false)
      break
    }
    case 'ContextMenu': case 'F10': {
      if (event.key==='F10' && !event.shiftKey) return
      const rect = viewport.value!.getBoundingClientRect()
      menu(rect.left+40,rect.top+Math.max(0,(current+1)*pitch-viewport.value!.scrollTop),current)
      break
    }
    default: return
  }
  event.preventDefault()
}
function drag(event:DragEvent, entry:Entry) {
  if (!event.dataTransfer || blocked.value || entry.error || drives.value || !props.dual) {
    event.preventDefault()
    return
  }
  if (!p.selected.has(entry.path)) p.selected = new Set([entry.path])
  event.dataTransfer.setData('application/x-portbridge',p.id)
  event.dataTransfer.effectAllowed='copy'
}

// In dual mode the entire row remains a native drag source for file copies.
let box:{x:number; y:number; pointer:number; source:HTMLElement; base:Set<string>} | undefined
let marquee = false
const bounds = ref<{left:string;top:string;width:string;height:string}>()
let frame = 0
function startBox(event:PointerEvent) {
  marquee = false
  const el = viewport.value!
  const rect = el.getBoundingClientRect()
  if (event.button || blocked.value || event.clientX >= rect.left + el.clientWidth) return
  const target = event.target as Element
  const row = target.closest<HTMLElement>('.file-row')
  if (row && (props.dual || target.closest('.name,input'))) return
  el.focus({preventScroll:true})
  const source = row || el
  source.setPointerCapture(event.pointerId)
  const keep = event.ctrlKey || event.metaKey
  if (!row && !keep) {
    p.selected.clear()
    anchor = cursor.value = -1
  }
  box = {source,x:event.clientX-rect.left, y:event.clientY-rect.top+el.scrollTop,
    pointer:event.pointerId,base:keep ? new Set(p.selected) : new Set()}
}
function moveBox(event:PointerEvent) {
  if (!box || box.pointer !== event.pointerId) return
  cancelAnimationFrame(frame)
  const el = viewport.value!
  const rect = el.getBoundingClientRect()
  const x = Math.max(0,Math.min(el.clientWidth,event.clientX-rect.left))
  const y = Math.max(0, Math.min(rect.height,event.clientY-rect.top)) + el.scrollTop
  if (Math.abs(box.x-x)+Math.abs(box.y-y)<4 && !bounds.value) return
  if (box.source !== el) {
    // The original row can leave the rendered window while selecting across pages.
    box.source = el
    el.setPointerCapture(event.pointerId)
  }
  marquee = true
  anchor = cursor.value = -1
  bounds.value = {left:Math.min(box.x,x)+'px', top:Math.min(box.y,y)+'px',
    width:Math.abs(box.x-x)+'px', height:Math.abs(box.y-y)+'px'}
  range(Math.floor(box.y/pitch),Math.floor(y/pitch),box.base)
  const old = el.scrollTop
  if (event.clientY < rect.top) el.scrollTop -= 14
  if (event.clientY > rect.bottom) el.scrollTop += 14
  if (el.scrollTop !== old) frame = requestAnimationFrame(()=>moveBox(event))
}
function stopBox() {
  cancelAnimationFrame(frame)
  if (box?.source.hasPointerCapture(box.pointer)) box.source.releasePointerCapture(box.pointer)
  box = bounds.value = undefined
}
onBeforeUnmount(stopBox)
</script>

<template>
  <div class="file-table grow" :class="{metadata}">
    <div class="file-grid file-label">
      <input type="checkbox" aria-label="全选" :disabled="blocked || !eligible.length"
        :checked="!!eligible.length && p.selected.size===eligible.length"
        :indeterminate="p.selected.size>0 && p.selected.size<eligible.length" @change="selectAll(true)">
      <button v-for="(title,key) in labels" :key="key" class="plain sort" :data-column="key"
        :aria-label="'按'+title+'排序'" :title="title" @click="sortBy(key)">
        {{ title }}<component :is="ascending?ArrowUp:ArrowDown" v-if="column===key"/>
      </button>
    </div>
    <div ref="viewport" class="scroller grow file-list" tabindex="0" aria-label="文件列表"
      :aria-busy="p.pending" @scroll="measure" @keydown="keydown"
      @contextmenu.prevent="menu($event.clientX,$event.clientY)"
      @pointerdown="startBox" @pointermove="moveBox" @pointerup="stopBox"
      @pointercancel="stopBox" @lostpointercapture.self="stopBox">
      <div v-if="entries.length" class="rows" :style="windowed.style">
        <div v-for="(entry,i) in windowed.rows" :key="entry.path" class="file-grid file-row"
          :title="describe(entry)" :aria-disabled="!!entry.error"
          :class="{selected:p.selected.has(entry.path),cursor:cursor===windowed.start+i,invalid:entry.error}"
          :draggable="dual && !drives && !blocked && !entry.error"
          @click="click($event,windowed.start+i)"
          @dblclick="enter(entry,$event)"
          @contextmenu.stop.prevent="menu($event.clientX,$event.clientY,windowed.start+i)"
          @dragstart="drag($event,entry)">
          <input type="checkbox" tabindex="-1" :aria-label="'选择 '+entry.name"
            :disabled="!!entry.error || blocked" :checked="p.selected.has(entry.path)">
          <span class="row name" :title="entry.name">
            <component :is="icon(entry)"/><span class="cut">{{ entry.name }}</span>
          </span>
          <span class="cut" data-column="type">{{ fileType(entry,drives) }}</span>
          <span class="size" data-column="size">{{ entry.isDirectory || entry.size<0 || entry.error ? '—' : formatSize(entry.size) }}</span>
          <time data-column="modified">{{ fileTime(entry) }}</time>
          <span class="cut" data-column="permissions">{{ entry.permissions || '—' }}</span>
          <span class="cut" data-column="owner">{{ entry.owner || '—' }}</span>
        </div>
      </div>
      <p v-else-if="!p.unavailable" class="empty-line">{{ p.pending?'正在读取…':filter || (!showHidden && p.list.entries.length)?'没有匹配的项目':'文件夹为空' }}</p>
      <div v-if="bounds" class="box-selection" :style="bounds"/>
    </div>
  </div>
</template>

<style scoped>
.file-table { display:flex; flex-direction:column; min-width:0; min-height:0; container-type:inline-size }
.file-table .file-grid {
  grid-template-columns:15px minmax(0,1fr) 78px 74px 128px;
  padding-inline:6px; gap:10px; font-size:12px
}
.metadata .file-grid { grid-template-columns:15px minmax(0,1fr) 70px 74px 128px 87px 68px }
.file-table:not(.metadata) [data-column=permissions],.file-table:not(.metadata) [data-column=owner] { display:none }
.file-table .file-label {
  flex:none; height:33px; min-height:0; margin:0; overflow:hidden; scrollbar-gutter:stable;
  padding-inline:10px; align-items:center
}
.file-label .sort {
  min-height:26px; font-size:12px; padding:0; gap:2px; justify-content:start;
  border-radius:4px; color:var(--muted)
}
.file-label .sort svg { width:13px; height:13px; color:var(--accent-text) }
.file-label .sort[data-column=size],.file-label .sort[data-column=modified] { justify-content:flex-end }
.file-table .file-list {
  margin:0; padding:0 4px; scrollbar-gutter:stable; position:relative; outline:none;
  overflow-x:hidden; overflow-anchor:none
}
.file-table .file-list:focus-visible .file-row.cursor { outline:1px solid var(--focus); outline-offset:-1px }
.file-table .file-row { height:var(--pitch); min-height:0; margin:0; color:var(--muted) }
.file-table .file-row .name { color:var(--ink); text-align:left }
.file-table .file-row [data-column=type] { text-align:left }
.file-table .file-row.invalid .name,.file-table .file-row.invalid svg { color:var(--danger) }
.file-table .file-row [data-column=permissions] { font-family:Consolas,monospace }
.file-table .file-grid [data-column=permissions] { padding-inline-start:14px }
.file-table .file-row.selected { color:var(--ink) }
.box-selection {
  pointer-events:none; position:absolute; border:1px solid var(--focus);
  background:color-mix(in srgb, var(--focus) 14%, transparent)
}
@container (max-width:670px) {
  .file-table .file-grid { grid-template-columns:15px minmax(0,1fr) 78px 74px 128px }
  [data-column=permissions],[data-column=owner] { display:none }
}
@container (max-width:503px) {
  .file-table .file-grid { grid-template-columns:15px minmax(0,1fr) 74px 128px }
  [data-column=type] { display:none }
}
@container (max-width:439px) {
  .file-table .file-grid { grid-template-columns:15px minmax(0,1fr) 68px }
  .file-table [data-column=modified] { display:none }
}
@container (max-width:285px) {
  .file-table .file-grid { grid-template-columns:15px minmax(0,1fr) }
  .file-table [data-column=size] { display:none }
}
</style>
