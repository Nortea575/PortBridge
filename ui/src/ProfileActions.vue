<script setup lang="ts">
import { FileOutput, Pencil, Trash2 } from '@lucide/vue'
import { active, ask, connection, perform } from './bridge'
import type { Profile } from './bridge'

const props = defineProps<{profile:Profile}>()
defineEmits<{edit:[]}>()

async function remove() {
  const {id,name} = props.profile
  if (await ask('删除服务器？', '从本机移除“' + name + '”及其转发规则。', '删除', {danger:true}))
    await perform('profile.delete', id)
}
</script>

<template>
  <button :disabled="active(connection(profile.id))" @click="$emit('edit')"><Pencil/>编辑服务器</button>
  <button @click="perform('profile.export',profile.id)"><FileOutput/>导出配置</button>
  <button :disabled="active(connection(profile.id))" class="negative" @click="remove"><Trash2/>删除服务器</button>
</template>
