import { computed, ref, watch } from 'vue'
import type { Ref } from 'vue'
import type { Entry } from './bridge'

// Keep one scroll surface for all rows, including directories with thousands of entries.
export function useRows<T>(items: Readonly<Ref<T[]>>, pitch: number) {
  const viewport = ref<HTMLElement>()
  const top = ref(0)
  const height = ref(0)
  function measure() {
    const el = viewport.value
    if (!el?.clientHeight) return
    top.value = el.scrollTop
    height.value = el.clientHeight
  }
  watch(viewport, (el, _, cleanup) => {
    if (!el) return
    const observer = new ResizeObserver(measure)
    observer.observe(el)
    cleanup(() => observer.disconnect())
    measure()
  })
  const rowsPerPage = computed(() => Math.max(1,Math.floor(height.value / pitch)))
  const windowed = computed(() => {
    const values = items.value
    const count = rowsPerPage.value + 21
    const start = Math.max(0, Math.min(Math.floor(top.value / pitch) - 10, values.length - count))
    return {
      start, rows:values.slice(start, start + count),
      style: {height:values.length * pitch+'px', paddingTop:start * pitch+'px', '--pitch':pitch+'px'},
    }
  })
  function reveal(index: number) {
    const el = viewport.value
    if (!el || index < 0) return
    const y = index * pitch
    if (y < el.scrollTop) el.scrollTop = y
    else if (y + pitch > el.scrollTop + el.clientHeight) el.scrollTop = y + pitch - el.clientHeight
    measure()
  }
  return {viewport, windowed, measure, reveal, rowsPerPage}
}

export function fileType(entry:Entry, drives:boolean) {
  if (entry.error) return '不可用'
  if (drives) return '驱动器'
  if (entry.isLink) return '链接'
  if (entry.isDirectory) return '文件夹'
  const dot = entry.name.lastIndexOf('.')
  return dot <= 0 || dot === entry.name.length - 1 ? '文件' : entry.name.slice(dot + 1).toUpperCase()+' 文件'
}

const time = new Intl.DateTimeFormat('zh-CN', {
  year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',hour12:false,
})
export function fileTime(entry:Entry) {
  const value = entry.modified && Date.parse(entry.modified)
  return typeof value === 'number' && Number.isFinite(value) ? time.format(value) : '—'
}

export const drivesPath = '::drives'

export function parentPath(path:string, remote:boolean) {
  if (!path || path === drivesPath || path === '/') return ''
  if (!remote && path.length <= 3) return drivesPath
  const cut = path.lastIndexOf(remote ? '/' : '\\')
  return path.slice(0,Math.max(remote ? 1 : 3, cut))
}
