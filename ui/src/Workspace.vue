<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { Cable, Ellipsis, FileOutput, Folder, Pencil, Plug, Power, Terminal, Trash2 } from '@lucide/vue'
import { active, address, ask, connection, notify, online, perform, report, request, statusLabel } from './bridge'
import type { Connection, Page, Profile } from './bridge'
import Terminals from './Terminals.vue'
import Files from './Files.vue'
import { createPair } from './files'
import Rules from './Rules.vue'
import Activity from './Activity.vue'

const props = defineProps<{profile: Profile; conn: Connection; visible: boolean}>()
const emit = defineEmits<{edit:[]; select:[id:string]}>()
const terminal = ref<InstanceType<typeof Terminals>>()
const files = ref<InstanceType<typeof Files>>()
const pair = ref(createPair('', props.profile.id))
const activity = ref<InstanceType<typeof Activity>>()
const tab = ref<Page>(initialTab())
const menu = ref<HTMLDetailsElement>()
function initialTab(): Page {
  if (props.profile.kind !== 'ssh') return 'files'
  if (props.profile.defaultPage !== 'auto') return props.profile.defaultPage
  return props.profile.rules.some(rule => rule.enabled) ? 'forward' : 'terminal'
}
watch(() => props.profile.defaultPage, () => { tab.value = initialTab() })
watch(() => props.visible, visible => { if (!visible && menu.value) menu.value.open = false })
const menuBusy = computed(() => active(props.conn))
const pending = computed(() => props.conn.ssh === 'connecting' || props.conn.files === 'connecting')
const ssh = computed(() => props.profile.kind === 'ssh')
const status = computed(() => {
  if (online(props.conn)) return '已连接'
  if (pending.value) return '连接中'
  if (props.conn.ssh==='disconnecting' || props.conn.files==='disconnecting') return '正在断开'
  if (props.conn.ssh==='failed' || props.conn.files==='failed') return '连接失败'
  return '未连接'
})
function closeMenu() { if (menu.value) menu.value.open = false }
async function switchTab(page: Page) {
  tab.value = page
  await nextTick()
  if (page === 'terminal') terminal.value?.activate()
  if (page === 'files') files.value?.activate()
}
defineExpose({switchTab, profileId:props.profile.id})
async function remove() {
  closeMenu()
  const {id,name} = props.profile
  if (await ask('删除服务器？', '从本机移除“' + name + '”及其转发规则。', '删除', {danger:true}))
    await perform('profile.delete', id)
}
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
        <button v-else-if="ssh" @click="login"><Plug/>连接 SSH</button>
        <details ref="menu" @keydown.esc="closeMenu" @focusout="!menu?.contains($event.relatedTarget as Node | null) && closeMenu()">
          <summary class="icon" aria-label="服务器操作"><Ellipsis/></summary>
          <div class="menu">
            <button :disabled="menuBusy" @click="closeMenu(); emit('edit')"><Pencil/>编辑服务器</button>
            <button @click="closeMenu(); perform('profile.export',profile.id)"><FileOutput/>导出配置</button>
            <button :disabled="menuBusy" class="negative" @click="remove"><Trash2/>删除服务器</button>
            <button @click="closeMenu(); perform('profile.disconnectAll')"><Power/>断开全部服务器</button>
          </div>
        </details>
      </div>
    </header>

    <nav v-if="ssh" class="tabs" aria-label="功能">
      <button :class="{chosen:tab==='terminal'}" @click="switchTab('terminal')"><Terminal/>终端<span v-if="conn.terminalIds.length">{{ conn.terminalIds.length }}</span></button>
      <button :class="{chosen:tab==='files'}" @click="switchTab('files')"><Folder/>文件<span v-if="conn.files==='online'" class="dot online"/></button>
      <button :class="{chosen:tab==='forward'}" @click="switchTab('forward')"><Cable/>转发<span v-if="conn.activeRuleIds.length">{{ conn.activeRuleIds.length }}</span></button>
      <div class="end services">
        <span :class="{positive:conn.ssh==='online',negative:conn.ssh==='failed'}">SSH {{ statusLabel[conn.ssh] }}</span>
        <span :class="{positive:conn.files==='online',negative:conn.files==='failed'}">SFTP {{ statusLabel[conn.files] }}</span>
        <span>转发 {{ conn.activeRuleIds.length }}/{{ profile.rules.length }}</span>
      </div>
    </nav>
    <Terminals v-if="ssh" v-show="tab==='terminal'" ref="terminal" :profile="profile" :conn="conn" :visible="visible && tab==='terminal'" @files="switchTab('files')"/>
    <Files v-show="tab==='files'" ref="files" :profile="profile" :pair="pair" :visible="visible && tab==='files'" @queue="activity?.showTransfers()"/>
    <Rules v-if="ssh && tab==='forward'" :profile="profile" :conn="conn"/>
    <Activity ref="activity" :profile="profile" @select="emit('select', $event)"/>
  </section>
</template>
