<script setup lang="ts">
import { ref, watch } from 'vue'
import { KeyRound } from '@lucide/vue'
import type { Column, Row } from './bridge'

const props = defineProps<{ columns: (string | Column)[]; rows: Row[]; offset?: number }>()
const selected = defineModel<number>('selected')
const emit = defineEmits<{ edit: [] }>()
const view = ref<HTMLDivElement>()
watch(() => props.rows, () => view.value!.scrollTo(0, 0))

function move(event: KeyboardEvent, delta: number) {
  const row = event.currentTarget as HTMLTableRowElement
  const body = row.parentElement as HTMLTableSectionElement
  body.rows[row.sectionRowIndex + delta]?.focus()
}
</script>

<template>
  <div ref="view" class="grid grow" tabindex="0">
    <table>
      <thead>
        <tr>
          <th class="index">#</th>
          <th v-for="(column, i) in columns" :key="i">
            <template v-if="typeof column === 'string'">{{ column }}</template>
            <template v-else>
              <KeyRound v-if="column.primaryKey" aria-label="主键" />{{ column.name }}
              <small>{{ column.type }}</small>
            </template>
          </th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="(row, i) in rows" :key="i" v-memo="[row, selected === i, offset]"
            :aria-selected="selected === i" :tabindex="i === (selected ?? 0) ? 0 : -1"
            @click="selected = i" @dblclick="selected = i; emit('edit')"
            @keydown.enter.prevent="selected = i; emit('edit')"
            @keydown.up.prevent="move($event, -1)" @keydown.down.prevent="move($event, 1)"
            @focus="selected = i">
          <td class="index">{{ i + 1 + (offset ?? 0) }}</td>
          <td v-for="(value, j) in row" :key="j" :title="value ?? undefined">
            <span v-if="value === null" class="literal">NULL</span>
            <span v-else-if="value === ''" class="literal">''</span>
            <template v-else>{{ value }}</template>
          </td>
        </tr>
      </tbody>
    </table>
    <div v-if="!rows.length" class="empty">暂无数据</div>
  </div>
</template>
