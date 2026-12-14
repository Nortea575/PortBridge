<script setup lang="ts">
import { ref } from 'vue'
import { ArrowLeft, ExternalLink, Monitor, Moon, RefreshCw, Sun } from '@lucide/vue'
import { perform } from './bridge'
import type { State } from './bridge'

const props = defineProps<{settings:State}>()
defineEmits<{back:[]}>()
const appearances = [
  {theme:'system', label:'跟随系统', icon:Monitor},
  {theme:'light', label:'浅色', icon:Sun},
  {theme:'dark', label:'深色', icon:Moon},
]
const switching = ref(false)
async function toggle(key:'startWithWindows'|'checkUpdatesOnStartup') {
  const {startWithWindows, checkUpdatesOnStartup} = props.settings
  switching.value = true
  await perform('app.settings', undefined, {startWithWindows, checkUpdatesOnStartup, [key]: !props.settings[key]})
  switching.value = false
}
</script>

<template>
  <section class="scroller settings">
    <div class="preferences">
      <button class="plain back" @click="$emit('back')"><ArrowLeft/>返回工作区</button>
      <h1>应用设置</h1>
      <div class="setting">
        <div><h3>外观</h3><p>同步应用和终端的配色。</p></div>
        <div class="segmented" role="group" aria-label="主题">
          <button v-for="item in appearances" :key="item.theme" :aria-pressed="item.theme===settings.theme" @click="perform('app.theme', undefined, {theme:item.theme})"><component :is="item.icon"/>{{ item.label }}</button>
        </div>
      </div>
      <div class="setting">
        <div><h3>登录 Windows 后启动</h3><p>启动后隐藏至托盘，服务器保持断开。</p></div>
        <button class="switch" role="switch" aria-label="登录 Windows 后启动" :aria-checked="settings.startWithWindows" :disabled="switching" @click="toggle('startWithWindows')"/>
      </div>
      <div class="setting">
        <div><h3>启动时检查更新</h3><p>检查 GitHub 稳定版，发现更新时提醒。</p></div>
        <button class="switch" role="switch" aria-label="启动时检查更新" :aria-checked="settings.checkUpdatesOnStartup" :disabled="switching" @click="toggle('checkUpdatesOnStartup')"/>
      </div>
      <div class="setting">
        <div><h3>PortBridge {{ settings.version }}</h3><p>{{ settings.updateMessage || 'Windows x64' }}</p></div>
        <button v-if="settings.updateAvailable" class="primary" @click="perform('app.openUpdate')">查看新版<ExternalLink/></button>
        <button v-else :disabled="settings.checking" @click="perform('app.checkUpdate')"><RefreshCw :class="{spin:settings.checking}"/>检查更新</button>
      </div>
    </div>
  </section>
</template>
