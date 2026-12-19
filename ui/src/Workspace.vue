<script setup lang="ts">
import { computed, defineAsyncComponent, ref, watch } from 'vue'
import { Cable, Ellipsis, Folder, Plug, Power, Terminal } from '@lucide/vue'
import { active, address, connection, notify, online, perform, report, request, statusLabel } from './bridge'
import type { Connection, Profile } from './bridge'
import ProfileActions from './ProfileActions.vue'
import Rules from './Rules.vue'
import Activity from './Activity.vue'

const props = defineProps<{profile: Profile; conn: Connection; visible: boolean}>()
const emit = defineEmits<{edit:[]; select:[id:string]; files:[]}>()
const Terminals = defineAsyncComponent(() => import('./Terminals.vue'))
const terminal = ref<InstanceType<typeof Terminals>>()
type Tab = 'terminal' | 'forward'
const tab = ref<Tab>(initialTab())
const inTerminal = computed(() => props.visible && tab.value==='terminal')
const mountedTerminal = ref(false)
const activateTerminal = ref(false)
const menu = ref<HTMLDetailsElement>()
function initialTab(): Tab {
  const {defaultPage,rules} = props.profile
  return defaultPage==='forward' || (defaultPage==='auto' && rules.some(rule => rule.enabled)) ? 'forward' : 'terminal'
}
watch(() => props.profile.defaultPage, () => { tab.value = initialTab() })
watch(() => props.visible, visible => { if (!visible && menu.value) menu.value.open = false })
watch(inTerminal, visible => {
  if (visible) mountedTerminal.value = true
  else activateTerminal.value = false
}, {immediate:true})
watch([terminal,activateTerminal], ([view,activate]) => {
  if (!view || !activate || !inTerminal.value) return
  activateTerminal.value = false
  view.activate()
}, {flush:'post'})
const menuBusy = computed(() => active(props.conn))
const pending = computed(() => props.conn.ssh === 'connecting' || props.conn.files === 'connecting')
const status = computed(() => {
  if (online(props.conn)) return '已连接'
  if (pending.value) return '连接中'
  if (props.conn.ssh==='disconnecting' || props.conn.files==='disconnecting') return '正在断开'
  if (props.conn.ssh==='failed' || props.conn.files==='failed') return '连接失败'
  return '未连接'
})
function closeMenu() { if (menu.value) menu.value.open = false }
function switchTab(page: Tab, activate=true) {
  tab.value = page
  activateTerminal.value = page==='terminal' && activate
}
defineExpose({switchTab, profileId:props.profile.id})
async function login() {
  const id = props.profile.id
  try {
    await request('ssh.connect', id)
    if (connection(id).ssh==='online') notify(props.profile.name + ' 已连接')
  } catch (error) { report(error as Error, id) }
}
</script>

<template>
  <section class="workspace">
    <header class="workspace-header">
      <div class="scope grow">
        <h1 class="cut" :title="profile.name">{{ profile.name }}</h1>
        <p class="row"><span class="cut" :title="address(profile)">{{ address(profile) }}</span>
          <span class="status" :class="{positive:online(conn), negative:status==='连接失败'}">{{ status }}</span></p>
      </div>
      <div class="row gap actions-right">
        <button v-if="menuBusy" :disabled="conn.busy" @click="perform('profile.disconnect', profile.id)">
          <Power/>{{ pending && !online(conn) ? '取消连接' : '断开' }}
        </button>
        <button v-else @click="login"><Plug/>连接 SSH</button>
        <details ref="menu" @keydown.esc="closeMenu" @focusout="!menu?.contains($event.relatedTarget as Node | null) && closeMenu()">
          <summary class="icon" aria-label="服务器操作"><Ellipsis/></summary>
          <div class="menu" @click="closeMenu">
            <ProfileActions :profile="profile" @edit="emit('edit')"/>
            <button @click="perform('profile.disconnectAll')"><Power/>断开全部服务器</button>
          </div>
        </details>
      </div>
    </header>

    <nav class="tabs" aria-label="功能">
      <button :class="{chosen:tab==='terminal'}" @click="switchTab('terminal')"><Terminal/>终端<span v-if="conn.terminalIds.length">{{ conn.terminalIds.length }}</span></button>
      <button @click="emit('files')"><Folder/>文件<span v-if="conn.files==='online'" class="dot online"/></button>
      <button :class="{chosen:tab==='forward'}" @click="switchTab('forward')"><Cable/>转发<span v-if="conn.activeRuleIds.length">{{ conn.activeRuleIds.length }}</span></button>
      <div class="end services">
        <span :class="{positive:conn.ssh==='online',negative:conn.ssh==='failed'}">SSH {{ statusLabel[conn.ssh] }}</span>
        <span :class="{positive:conn.files==='online',negative:conn.files==='failed'}">SFTP {{ statusLabel[conn.files] }}</span>
        <span>转发 {{ conn.activeRuleIds.length }}/{{ profile.rules.length }}</span>
      </div>
    </nav>
    <Terminals v-if="mountedTerminal" v-show="tab==='terminal'" ref="terminal" :profile="profile" :conn="conn" :visible="inTerminal" @files="emit('files')"/>
    <Rules v-if="tab==='forward'" :profile="profile" :conn="conn"/>
    <Activity :profile="profile" @select="emit('select', $event)"/>
  </section>
</template>
