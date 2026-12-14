<script setup lang="ts">
import { computed, markRaw, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { Terminal } from '@xterm/xterm'
import { FitAddon } from '@xterm/addon-fit'
import '@xterm/xterm/css/xterm.css'
import { Copy, Folder, Plus, SquareTerminal, X } from '@lucide/vue'
import { address, ask, connection, notify, report, request, send, state, terminals } from './bridge'
import type { Connection, Profile } from './bridge'

const props = defineProps<{profile:Profile; conn:Connection; visible:boolean}>()
defineEmits<{files:[]}>()
type Tab = {
  id:string; session:string; label:string; title:string
  term: Terminal; fit:FitAddon; ended:boolean; ready:boolean
}
const tabs = ref<Tab[]>([])
const selected = ref('')
const current = computed(() => tabs.value.find(t => t.id===selected.value))
const opening = ref(false)
const loading = computed(() => opening.value || props.conn.ssh==='connecting' || props.conn.ssh==='disconnecting')
const pane = ref<HTMLDivElement>()
const encoder = new TextEncoder()
const palette = computed(() => state.value!.dark ? {
  background:'#161819', foreground:'#f5f5f2', cursor:'#d9fb06', cursorAccent:'#181e02', selectionBackground:'#415323',
  black:'#323739', red:'#ff908b', green:'#aff0a4', yellow:'#ffde7c', blue:'#87b7ff', magenta:'#f6a5d1', cyan:'#78d8dc', white:'#ebeeeb',
  brightBlack:'#a2a9ad',brightRed:'#ffb7ae',brightGreen:'#d1f9ba',brightYellow:'#fff0af',brightBlue:'#b0d3ff',brightMagenta:'#fbcbe6',brightCyan:'#a0eced',brightWhite:'#ffffff',
} : {
  background:'#fdfefc', foreground:'#191b15', cursor:'#455600', cursorAccent:'#fdfefc', selectionBackground:'#daeab4',
  black:'#131714', red:'#ac2f26', green:'#2d641d', yellow:'#865500', blue:'#1755b0', magenta:'#983667', cyan:'#00666f', white:'#63675f',
  brightBlack:'#606a5b',brightRed:'#cb4034',brightGreen:'#388038',brightYellow:'#916b00',brightBlue:'#2e6cca',brightMagenta:'#b32870',brightCyan:'#147b7f',brightWhite:'#484d43',
})
watch(palette, colors => { for (const t of tabs.value) t.term.options.theme = colors })
function fit() {
  if (props.visible && pane.value?.clientWidth && pane.value.clientHeight && current.value?.term.element) {
    current.value.fit.fit()
  }
}
const observer = new ResizeObserver(() => fit())
watch(pane, element => { observer.disconnect(); if (element) observer.observe(element) })
function focus() {
  fit()
  if (props.visible && current.value?.ready && !current.value.ended && !document.querySelector('dialog[open]')) current.value.term.focus()
}
watch(() => [selected.value, props.visible], focus, {flush:'post'})
function closeStream(t:Tab) {
  terminals.delete(t.id)
  t.term.options.disableStdin = true
  t.ended = true
}
watch(() => props.conn.sshId, id => {
  for (const t of tabs.value) if (t.session!==id) closeStream(t)
})
function remove(t:Tab) {
  const index = tabs.value.indexOf(t)
  if (index < 0) return
  tabs.value.splice(index, 1)
  terminals.delete(t.id)
  t.term.dispose()
  if (selected.value===t.id) selected.value = tabs.value[Math.min(index, tabs.value.length-1)]?.id ?? ''
}
async function close(t:Tab) {
  if (!t.ended) {
    if (!await ask('关闭终端？', address(props.profile)+' 的 '+t.label+' 将结束。', '关闭终端', {danger:true})) return
    if (!t.ended) {
      try { await request('terminal.close', props.profile.id, {terminalId:t.id}, t.session) }
      catch (error) { report(error as Error, props.profile.id); return }
    }
  }
  remove(t)
}
async function copy(t:Tab) {
  if (!t.term.hasSelection()) return
  try { await navigator.clipboard.writeText(t.term.getSelection()); notify('已复制选中文本') }
  catch (error) { report(error as Error) }
}
async function paste(t:Tab, text:string) {
  if (!text || t.ended || !t.ready) return
  if (/[\n\r]/.test(text) && !await ask('粘贴多行内容？', address(props.profile)+' · '+t.label+'\n\n'+text, '粘贴')) return
  if (props.visible && selected.value===t.id && !t.ended) {
    t.term.paste(text)
    t.term.focus()
  }
}
async function open() {
  if (loading.value) return
  opening.value = true
  const id = props.profile.id
  let tab: Tab | undefined
  try {
    const session = props.conn.ssh==='online' ? props.conn.sshId : await request<string>('ssh.connect',id)
    const terminalId = crypto.randomUUID()
    const term = markRaw(new Terminal({
      theme:palette.value, cursorBlink:true, scrollback:5000, fontSize:14, lineHeight:1.18,
      fontFamily:'Consolas, "Microsoft YaHei UI", monospace', allowProposedApi:false,
    }))
    const fitAddon = markRaw(new FitAddon())
    term.loadAddon(fitAddon)
    tabs.value.push({id:terminalId, session, label:'终端 '+(++number), title:'', term, fit:fitAddon, ended:false, ready:false})
    selected.value = terminalId
    const t = tab = tabs.value[tabs.value.length-1]
    await nextTick()
    const container = document.getElementById('terminal-'+terminalId)!
    term.open(container)
    fit()
    const signal = (action:string, data:object) => send('terminal.'+action, id, {terminalId,...data}, session)
    term.onData(text => {
      if (!t.ready || t.ended || connection(id).sshId !== session) return
      const bytes = encoder.encode(text)
      for (let i=0; i<bytes.length; i+=16384) {
        signal('input', {bytes:btoa(String.fromCharCode(...bytes.subarray(i,i+16384)))})
      }
    })
    term.onTitleChange(text => { t.title = text })
    term.onResize(({cols, rows}) => { if (t.ready && !t.ended) signal('resize', {columns:cols, rows}) })
    term.attachCustomKeyEventHandler(event => {
      if (event.ctrlKey && event.shiftKey && event.code==='KeyC') {
        event.preventDefault()
        if (event.type==='keydown') void copy(t)
        return false
      }
      if (event.ctrlKey && event.shiftKey && event.code==='KeyV') return false
      return true
    })
    container.addEventListener('paste', event => {
      event.preventDefault()
      event.stopImmediatePropagation()
      void paste(t, event.clipboardData?.getData('text/plain') ?? '')
    }, true)
    terminals.set(terminalId, {
      sessionId:session, profileId:id,
      write:(bytes, ack) => term.write(bytes, ack),
      close:() => closeStream(t),
    })
    const columns=term.cols, rows=term.rows
    await request('terminal.open', id, {terminalId, columns, rows}, session)
    t.ready = true
    if (!t.ended && (columns!==term.cols || rows!==term.rows)) signal('resize', {columns:term.cols, rows:term.rows})
    focus()
  } catch (error) {
    if (tab) remove(tab)
    report(error as Error, id)
  } finally { opening.value = false }
}
let number = 0
onBeforeUnmount(() => { observer.disconnect(); for (const t of tabs.value) { terminals.delete(t.id); t.term.dispose() } })
defineExpose({ activate: () => tabs.value.length ? focus() : open() })
</script>

<template>
  <section v-if="!tabs.length" class="empty-service grow">
    <div>
      <SquareTerminal class="service-symbol"/>
      <h2>{{ loading ? '正在连接终端' : 'SSH 终端' }}</h2>
      <p class="cut">{{ address(profile) }}</p>
      <div class="row gap">
        <button class="primary" :disabled="loading" @click="open"><SquareTerminal/>打开终端</button>
        <button @click="$emit('files')"><Folder/>浏览文件</button>
      </div>
    </div>
  </section>
  <section v-else class="terminal-section grow">
    <div class="row term-strip">
      <div class="term-tabs">
        <div v-for="t in tabs" :key="t.id" class="row" :class="{active:selected===t.id}">
          <button class="plain" :title="t.title || t.label" @click="selected=t.id; focus()">{{ t.label }}{{ t.ended?' · 已结束':'' }}</button>
          <button class="icon small" :aria-label="'关闭'+t.label" :disabled="!t.ready" @click="close(t)"><X/></button>
        </div>
      </div>
      <button class="icon" title="新建终端" aria-label="新建终端" :disabled="loading" @click="open"><Plus/></button>
      <button v-if="current" title="复制所选内容 (Ctrl+Shift+C)" aria-label="复制所选内容" class="icon end" @click="copy(current)"><Copy/></button>
    </div>
    <div ref="pane" class="terminal-pane grow">
      <div v-for="t in tabs" :id="'terminal-'+t.id" v-show="selected===t.id" :key="t.id" class="terminal-view"></div>
    </div>
    <button v-if="current?.ended" class="plain restart" :disabled="loading" @click="open"><Plus/>连接已结束，打开新终端</button>
  </section>
</template>
