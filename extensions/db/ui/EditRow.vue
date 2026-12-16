<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { KeyRound, LoaderCircle } from '@lucide/vue'
import type { Column, Row } from './bridge'

const props = defineProps<{
  action: 'insert' | 'update' | 'delete'
  table: string
  columns: Column[]
  row?: Row
  transaction: boolean
  busy: string
  error: string
}>()
const emit = defineEmits<{ close: []; save: [values: Record<string, string | null>] }>()
const title = { insert: '新增', update: '修改', delete: '删除' }[props.action]
const dialog = ref<HTMLDialogElement>()
const discard = ref(false)
const fields = ref(props.columns.map((column, i) => ({
  column,
  writable: props.action !== 'delete' && !column.generated && !column.binary &&
    (props.action === 'insert' || !column.primaryKey),
  mode: !props.row ? 'default' : props.row[i] === null ? 'null' : 'value',
  text: props.row?.[i] ?? '',
})))
const values = computed(() => Object.fromEntries(fields.value.flatMap(({ writable, column, mode, text }, i) => {
  if (!writable || mode === 'default') return []
  const value = mode === 'null' ? null : text
  return props.row?.[i] === value ? [] : [[column.name, value]]
})))
const changed = computed(() => Object.keys(values.value).length > 0)

function leave() {
  if (props.busy) return
  if (changed.value) discard.value = !discard.value
  else emit('close')
}
onMounted(() => dialog.value!.showModal())
</script>

<template>
  <dialog ref="dialog" @cancel.prevent="leave">
    <header>
      <h2>{{ title }}记录</h2>
      <small class="cut" :title="table">{{ table }}</small>
    </header>
    <div v-if="action === 'delete'" class="negative warning">将按下列主键删除这条记录。</div>
    <div class="edit-fields scroller">
      <template v-for="({ column, writable, mode, text }, i) in fields" :key="column.name">
        <section v-if="action !== 'delete' || column.primaryKey" class="edit-field">
          <div class="row gap">
            <KeyRound v-if="column.primaryKey" aria-label="主键" />
            <label :for="'field-' + i" class="cut" :title="column.name">{{ column.name }}</label>
            <small class="cut">{{ column.type }}</small>
            <select v-if="writable" v-model="fields[i].mode" :disabled="!!busy" class="end" :aria-label="column.name + ' 赋值方式'"
                    @change="fields[i].mode === 'default' && (fields[i].text = '')">
              <option v-if="action === 'insert'" value="default">默认值</option>
              <option value="value">指定值</option>
              <option v-if="column.nullable" value="null">NULL</option>
            </select>
            <small v-else-if="action !== 'delete'" class="end">{{ column.generated ? '自动生成' : '只读' }}</small>
          </div>
          <textarea v-if="writable && mode !== 'null'" :id="'field-' + i" v-model="fields[i].text"
                    :placeholder="mode === 'default' ? '留空使用默认值' : '空字符串'"
                    :disabled="!!busy" :rows="text.includes('\n') || text.length > 62 ? 3 : 1"
                    spellcheck="false" @input="fields[i].mode = 'value'" />
          <p v-else class="value">{{ mode === 'default' ? '默认值' : mode === 'null' ? 'NULL' : text }}</p>
        </section>
      </template>
    </div>
    <div v-if="error" role="alert" class="alert">{{ error }}</div>
    <footer v-if="discard" class="row gap">
      <small class="first">放弃未保存的更改？</small>
      <button @click="discard = false">继续编辑</button>
      <button class="danger" @click="emit('close')">放弃更改</button>
    </footer>
    <footer v-else class="row gap">
      <small class="first">{{ transaction ? '更改将写入当前事务' : '确认后立即写入数据库' }}</small>
      <button :disabled="!!busy" @click="leave">取消</button>
      <button id="save-row" :class="action === 'delete' ? 'danger' : 'primary'"
              :disabled="!!busy || (action === 'update' && !changed)" @click="emit('save', values)">
        <LoaderCircle v-if="busy" class="spin" />确认{{ title }}
      </button>
    </footer>
  </dialog>
</template>
