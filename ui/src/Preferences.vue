<script setup lang="ts">
import { ref } from 'vue'
import { ArrowLeft, Download, ExternalLink, Monitor, Moon, Puzzle, RefreshCw, Settings2, Sun } from '@lucide/vue'
import { formatSize, perform } from './bridge'
import ExtensionMarket from './ExtensionMarket.vue'
import type { State } from './bridge'

const props = defineProps<{settings:State}>()
defineEmits<{back:[]}>()
const appearances = [
  {theme:'system', label:'跟随系统', icon:Monitor},
  {theme:'light', label:'浅色', icon:Sun},
  {theme:'dark', label:'深色', icon:Moon},
]
const switching = ref(false)
const market = ref(false)
function showMarket() {
  market.value = true
  if (!props.settings.market.tag && !props.settings.market.action) perform('market.refresh')
}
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
      <nav class="preference-tabs" aria-label="应用设置">
        <button class="plain" :aria-pressed="!market" @click="market=false"><Settings2/>通用</button>
        <button class="plain" id="show-market" :aria-pressed="market" @click="showMarket"><Puzzle/>拓展市场</button>
      </nav>
      <ExtensionMarket v-if="market" :market="settings.market"/>
      <template v-else>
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
        <div class="grow">
          <h3>PortBridge {{ settings.version }}</h3>
          <p role="status">{{ settings.updateMessage || 'Windows x64' }}</p>
          <template v-if="settings.update.canCancel">
            <progress :max="settings.update.size" :value="settings.update.received" aria-label="更新下载进度"/>
            <small>{{ formatSize(settings.update.received) }} / {{ formatSize(settings.update.size) }}</small>
          </template>
        </div>
        <div class="row gap update-actions">
          <button v-if="settings.update.canCancel" @click="perform('update.cancel')">取消下载</button>
          <template v-else-if="!settings.update.busy">
            <button v-if="settings.updateAvailable" class="icon" title="查看 GitHub 发布页" aria-label="查看发布页" @click="perform('app.openUpdate')"><ExternalLink/></button>
            <button :class="{icon:settings.updateAvailable}" :disabled="settings.checking" aria-label="检查更新" title="检查更新" @click="perform('app.checkUpdate')">
              <RefreshCw :class="{spin:settings.checking}"/><template v-if="!settings.updateAvailable">检查更新</template>
            </button>
            <button v-if="settings.update.canInstall" id="install-update" class="primary" @click="perform('update.install')">
              <Download/>下载并安装 {{ settings.update.version }}
            </button>
          </template>
        </div>
      </div>
      </template>
    </div>
  </section>
</template>
