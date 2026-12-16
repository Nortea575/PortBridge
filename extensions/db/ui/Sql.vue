<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Play, SquareTerminal } from '@lucide/vue'
import Grid from './Grid.vue'
import type { Query } from './bridge'

const props = defineProps<{
  busy: string
  transaction: boolean
  result?: { sets: Query[]; elapsed: number; affected: number }
}>()
const emit = defineEmits<{ execute: [statement: string, limit: number] }>()
const text = defineModel<string>({ required: true })
const editor = ref<HTMLTextAreaElement>()
const limit = ref(200)
const index = ref(0)
const current = computed(() => props.result?.sets[index.value])
watch(() => props.result, () => { index.value = 0 })

function run() {
  if (props.busy) return
  const { selectionStart, selectionEnd } = editor.value!
  const statement = selectionStart === selectionEnd ? text.value : text.value.slice(selectionStart, selectionEnd)
  if (statement.trim()) emit('execute', statement, limit.value)
}
</script>

<template>
  <section class="sql grow">
    <div class="toolbar row gap">
      <button id="run" class="primary" :disabled="!!busy || !text.trim()" title="执行所选 SQL 或全部 SQL (Ctrl + Enter)" @click="run">
        <Play />执行
      </button>
      <small class="cut">Ctrl + Enter · 选中执行或全部执行</small>
      <select id="limit" v-model.number="limit" aria-label="每个结果集最多显示行数" class="end">
        <option v-for="n in [50, 200, 500, 1000]" :key="n" :value="n">最多 {{ n }} 行</option>
      </select>
    </div>
    <textarea id="sql" ref="editor" v-model="text" aria-label="SQL 编辑器" autocomplete="off"
              placeholder="输入 SQL 语句…" spellcheck="false" autocorrect="off"
              @keydown.ctrl.enter.prevent="run" />
    <small class="sql-hint">
      SQL 按原文执行，{{ transaction ? '部分语句会隐式提交。' : '当前为自动提交模式。' }}请使用顶部按钮管理事务。
    </small>
    <div v-if="result" class="toolbar outcome row gap">
      <select v-if="result.sets.length > 1" id="result-index" v-model.number="index" aria-label="结果集">
        <option v-for="(_, i) in result.sets" :key="i" :value="i">结果 {{ i + 1 }}</option>
      </select>
      <b v-else>执行结果</b>
      <span v-if="current">{{ current.rows.length }} 行{{ current.truncated ? '（已截断）' : '' }}</span>
      <span v-if="result.affected >= 0">影响 {{ result.affected }} 行</span>
      <small class="end">{{ result.elapsed }} ms</small>
    </div>
    <Grid v-if="current" :key="index" :columns="current.columns" :rows="current.rows" />
    <div v-else class="empty grow">
      <SquareTerminal />
      <span>{{ result ? '执行成功，未返回结果集' : '执行后在此查看结果' }}</span>
    </div>
  </section>
</template>
