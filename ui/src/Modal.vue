<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { X } from '@lucide/vue'

defineProps<{ title: string }>()
defineEmits<{ cancel: [] }>()
const dialog = ref<HTMLDialogElement>()
onMounted(() => dialog.value!.showModal())
</script>

<template>
  <dialog ref="dialog" :aria-label="title" @cancel.prevent="$emit('cancel')">
    <header class="row gap">
      <h2 class="grow">{{ title }}</h2>
      <button type="button" aria-label="关闭" class="icon" @click="$emit('cancel')"><X /></button>
    </header>
    <slot />
  </dialog>
</template>
