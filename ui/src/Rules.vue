<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ArrowRight, Cable, Copy, ExternalLink, Pencil, Play, Plus, Square, Trash2 } from '@lucide/vue'
import { ask, notify, perform, report, request, send } from './bridge'
import type { Connection, Profile, Rule } from './bridge'
import Modal from './Modal.vue'

const props = defineProps<{profile:Profile; conn:Connection}>()
const draft = ref<Rule>()
const form = ref<HTMLFormElement>()
const original = ref('')
const dirty = computed(() => !!draft.value && JSON.stringify(draft.value)!==original.value)
watch(dirty, value => send('app.dirty', undefined, {dirty:value}))
const error = ref('')
const saving = ref(false)
const pending = ref(false)
const running = (r:Rule) => props.conn.activeRuleIds.includes(r.id)
const starting = (r:Rule) => props.conn.startingRuleIds.includes(r.id)
function status(r:Rule) {
  if (running(r)) return '监听中'
  if (starting(r)) return '启动中'
  if (props.conn.ruleErrors[r.id]) return '启动失败'
  return r.enabled ? '已停止' : '已停用'
}
const remaining = computed(() => props.profile.rules.filter(r => r.enabled && !running(r)))
const locked = computed(() => pending.value || props.conn.busy || props.conn.ssh==='connecting' || props.conn.ssh==='disconnecting')
function local(r:Rule) {
  const host = '127.0.0.1:'+r.localPort
  return r.protocol==='tcp' ? host : r.protocol+'://'+host+(r.path || '/')
}
function edit(rule?:Rule) {
  draft.value = rule ? {...rule} : {
    id:'', enabled:true, name:'', localPort:18080, targetHost:'127.0.0.1', targetPort:8080, protocol:'http', path:'/',
  }
  original.value = JSON.stringify(draft.value)
  error.value = ''
}
async function dismiss() {
  if (saving.value) return
  if (dirty.value) {
    const choice = await ask('保存映射修改？', '离开后，尚未保存的修改将丢失。', '保存并继续', {alternate:'放弃修改'})
    if (choice===0) return
    if (choice===1) return save()
  }
  draft.value = undefined
}
async function save() {
  if (saving.value || !form.value?.reportValidity()) return
  saving.value = true
  try {
    await request('rule.save', props.profile.id, {rule:{...draft.value}})
    draft.value = undefined
  } catch (e) { error.value = (e as Error).message }
  finally { saving.value = false }
}
async function remove() {
  const rule = draft.value!
  if (await ask('删除映射？', props.profile.name+' · '+rule.name+'\n'+local(rule), '删除', {danger:true})) {
    try { await request('rule.delete', props.profile.id, {ruleId:rule.id}); draft.value = undefined }
    catch(e) { error.value = (e as Error).message }
  }
}
async function toggle(start:boolean, ruleId?:string) {
  if (locked.value) return
  const id = props.profile.id
  pending.value = true
  try {
    const session = props.conn.ssh==='online' ? props.conn.sshId : await request<string>('ssh.connect',id)
    await request(start ? 'forward.start':'forward.stop', id, {ruleId}, session)
  } catch (error) { report(error as Error, id) }
  finally { pending.value = false }
}
async function copy(rule:Rule) {
  try {
    await request('rule.copy', props.profile.id, {ruleId:rule.id})
    notify(running(rule) ? '已复制本机地址' : '已复制地址，映射尚未启动')
  } catch (error) { report(error as Error, props.profile.id) }
}
</script>

<template>
  <section v-if="!profile.rules.length" class="empty-service grow">
    <div>
      <Cable class="service-symbol"/>
      <h2>添加端口映射</h2>
      <p>在本机访问 SSH 服务器所在网络的服务。</p>
      <button class="primary" @click="edit()"><Plus/>添加映射</button>
    </div>
  </section>
  <section v-else class="rules grow">
    <div class="row gap rule-tools">
      <h2 class="grow">端口映射</h2>
      <button :disabled="locked" @click="edit()"><Plus/>添加映射</button>
      <button v-if="conn.activeRuleIds.length" :disabled="locked" @click="toggle(false)"><Square/>全部停止</button>
      <button v-if="remaining.length" :disabled="locked" class="primary" @click="toggle(true)"><Play/>{{ conn.ssh==='online' ? '启动已启用项' : '连接并转发' }}</button>
    </div>
    <div class="scroller grow">
      <div class="rule-row rule-labels"><span>服务</span><span>本机入口</span><span></span><span>目标地址</span><span>操作</span></div>
      <div v-for="rule in profile.rules" :key="rule.id" class="rule-row">
        <div class="rule-name">
          <strong class="cut" :title="rule.name">{{ rule.name }}</strong>
          <small :title="conn.ruleErrors[rule.id]" :class="{positive:running(rule), negative:conn.ruleErrors[rule.id]}">
            <span class="dot" :class="{online:running(rule), pending:starting(rule), failed:conn.ruleErrors[rule.id]}"/>
            <span class="cut">{{ status(rule) }} · {{ rule.protocol.toUpperCase() }}</span>
          </small>
        </div>
        <span class="cut endpoint" :title="local(rule)">{{ local(rule) }}</span>
        <ArrowRight class="muted"/>
        <span class="cut endpoint" :title="rule.targetHost+':'+rule.targetPort">{{ rule.targetHost }}:{{ rule.targetPort }}</span>
        <div class="rule-actions">
          <button v-if="rule.protocol!=='tcp'" class="icon" title="在浏览器中打开" aria-label="打开" :disabled="!running(rule)" @click="perform('rule.open', profile.id, {ruleId:rule.id},conn.sshId)"><ExternalLink/></button>
          <button class="icon" title="复制地址" aria-label="复制地址" @click="copy(rule)"><Copy/></button>
          <button class="icon" :title="running(rule)?'请先停止映射':'编辑映射'" aria-label="编辑映射" :disabled="running(rule) || locked" @click="edit(rule)"><Pencil/></button>
          <button class="rule-power" :disabled="!rule.enabled || locked" @click="toggle(!running(rule),rule.id)">
            <Square v-if="running(rule)"/><Play v-else/>{{ running(rule) ? '停止':'启动' }}
          </button>
        </div>
      </div>
    </div>
  </section>
  <Modal v-if="draft" :title="draft.id?'编辑映射':'添加映射'" @cancel="dismiss">
    <form ref="form" @submit.prevent="save">
      <div class="fields">
        <label>服务名称<input v-model.trim="draft.name" autofocus placeholder="例如，管理台" required></label>
        <label>协议<select v-model="draft.protocol"><option value="http">HTTP</option><option value="https">HTTPS</option><option value="tcp">TCP</option></select></label>
        <label>目标主机<input v-model.trim="draft.targetHost" required spellcheck="false"></label>
        <label>目标端口<input v-model.number="draft.targetPort" required type="number" min="1" max="65535"></label>
        <label v-if="draft.protocol!=='tcp'">网页路径<input v-model.trim="draft.path" spellcheck="false" placeholder="/"></label>
        <label>本地端口<input v-model.number="draft.localPort" required type="number" min="1" max="65535"></label>
        <label class="check span"><input v-model="draft.enabled" type="checkbox">启用此映射</label>
      </div>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      <footer class="actions">
        <button v-if="draft.id" type="button" class="negative plain first" @click="remove"><Trash2/>删除</button>
        <button type="button" :disabled="saving" @click="dismiss">取消</button>
        <button class="primary" :disabled="saving">保存映射</button>
      </footer>
    </form>
  </Modal>
</template>
