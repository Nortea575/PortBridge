<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { ArrowLeft, ArrowRight, FileInput, FolderOpen, FolderSync, KeyRound, LockKeyhole, Terminal } from '@lucide/vue'
import { ask, protocols, request, send } from './bridge'
import type { Profile, Protocol } from './bridge'

const props = defineProps<{ profile?: Profile; first: boolean }>()
const emit = defineEmits<{ done: []; import: [] }>()
const icons = { ssh: Terminal, ftp: FolderSync, ftps: LockKeyhole }
const initial: Profile = props.profile ? { ...props.profile, rules: [] } : {
  id: '', host:'', user:'', port:22, name:'', auth:'password', keyPath:'', kind:'ssh', rules:[], defaultPage:'auto',
}
const draft = ref({ ...initial })
const nameInput = ref<HTMLInputElement>()
const form = ref<HTMLFormElement>()
const token = ref<string>()
const error = ref('')
const saving = ref(false)
const dirty = computed(() => !!token.value || JSON.stringify(draft.value) !== JSON.stringify(initial))
watch(dirty, value => send('app.dirty', undefined, {dirty:value}))
onBeforeUnmount(() => { if (dirty.value) send('app.dirty', undefined, {dirty:false}) })
function changeProtocol(kind: Protocol) {
  if (draft.value.kind === kind) return
  draft.value.kind = kind
  draft.value.defaultPage = kind === 'ssh' ? 'auto' : 'files'
  draft.value.port = kind === 'ssh' ? 22 : 21
  draft.value.auth = 'password'
  draft.value.keyPath = ''
  token.value = undefined
  error.value = ''
}
async function pickKey() {
  try {
    const choice = await request<{name:string; token:string}>('profile.key', initial.id || undefined)
    draft.value.keyPath = choice.name
    token.value = choice.token
    error.value = ''
  } catch (e) { if ((e as Error).message !== '已取消') error.value = (e as Error).message }
}
async function save() {
  if (saving.value || !form.value?.reportValidity()) return false
  const profile = { ...draft.value, rules:[] }
  if (profile.auth === 'key' && !profile.keyPath) {
    error.value = '请选择本机私钥文件。'
    return false
  }
  if (profile.auth === 'password') profile.keyPath = ''
  saving.value = true
  try {
    await request('profile.save', profile.id || undefined, { profile, keyToken:profile.auth==='key' ? token.value : undefined })
    emit('done')
    return true
  } catch (e) { error.value = (e as Error).message; return false }
  finally { saving.value = false }
}
async function leave() {
  if (saving.value) return false
  if (!dirty.value) return true
  const action = await ask('保存服务器设置？', '离开后，尚未保存的修改将丢失。', '保存并继续', {alternate:'放弃修改'})
  if (action === 1) return save()
  if (action === 2) {
    draft.value = { ...initial }
    token.value = undefined
    error.value = ''
    return true
  }
  return false
}
async function back() { if (await leave()) emit('done') }
defineExpose({ leave, focus: () => nextTick(() => nameInput.value?.focus()) })
</script>

<template>
  <section class="editor-page scroller">
    <form ref="form" class="editor" @submit.prevent="save">
      <button v-if="!first" class="plain back" type="button" @click="back"><ArrowLeft/>返回工作区</button>
      <div class="row gap heading">
        <h1 class="grow">{{ profile ? '编辑服务器' : '新建连接' }}</h1>
        <button v-if="!profile" type="button" class="plain" @click="emit('import')"><FileInput/>导入配置</button>
      </div>
      <p v-if="first" class="muted">添加第一台服务器，开始使用终端、文件传输或端口转发。</p>
      <div class="segmented protocol" role="group" aria-label="连接协议">
        <button v-for="(label, kind) in protocols" :key="kind" type="button"
          :disabled="!!profile?.rules.length && kind !== 'ssh'"
          :aria-pressed="draft.kind === kind" @click="changeProtocol(kind)">
          <component :is="icons[kind]"/>{{ label }}
        </button>
      </div>
      <div class="fields">
        <label class="span">连接名称<input ref="nameInput" v-model.trim="draft.name" placeholder="例如，开发服务器" required autocomplete="off"></label>
        <label>主机地址<input v-model.trim="draft.host" placeholder="主机名或 IP 地址" required spellcheck="false" autocomplete="off"></label>
        <label>端口<input v-model.number="draft.port" type="number" min="1" max="65535" required></label>
        <label :class="{span:draft.kind!=='ssh'}">用户名<input v-model.trim="draft.user" placeholder="登录账号" autocomplete="off" spellcheck="false" required></label>
        <label v-if="draft.kind==='ssh'">认证方式
          <select v-model="draft.auth"><option value="password">密码</option><option value="key">私钥文件</option></select>
        </label>
        <button v-if="draft.auth==='key'" class="span" type="button" @click="pickKey"><FolderOpen/><span class="cut">{{ draft.keyPath || '选择私钥文件' }}</span></button>
        <label v-if="draft.kind==='ssh'" class="span">默认页面
          <select v-model="draft.defaultPage" aria-label="默认页面">
            <option value="auto">自动 · 已启用规则时打开转发，否则打开终端</option>
            <option value="terminal">终端</option>
            <option value="files">文件 · SFTP</option>
            <option value="forward">转发</option>
          </select>
        </label>
      </div>
      <p class="hint" :class="{negative:draft.kind==='ftp'}">
        <KeyRound v-if="draft.auth==='key'"/><LockKeyhole v-else/>
        {{ draft.kind==='ftp' ? 'FTP 明文传输密码和文件。建议使用显式 FTPS。' : '连接时再输入' + (draft.auth==='key' ? '私钥口令' : '密码') + '，仅供本次使用。' }}
      </p>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      <footer class="actions">
        <button v-if="!first" type="button" :disabled="saving" @click="back">取消</button>
        <button class="primary" :disabled="saving">{{ profile ? '保存修改' : '添加服务器' }}<ArrowRight/></button>
      </footer>
    </form>
  </section>
</template>
