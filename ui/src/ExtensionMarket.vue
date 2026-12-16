<script setup lang="ts">
import { Database, Download, FileArchive, PackageOpen, Puzzle, RefreshCw, Trash2 } from '@lucide/vue'
import { formatSize, perform } from './bridge'
import type { State } from './bridge'

defineProps<{ market: State['market'] }>()
</script>

<template>
  <section class="market" aria-label="拓展市场">
    <div class="market-heading row gap">
      <div class="grow">
        <h2>可用拓展</h2>
        <p>GitHub · Nortea575/PortBridge <span v-if="market.tag">· {{ market.tag }}</span></p>
      </div>
      <button id="import-extension" :disabled="!!market.action" @click="perform('market.import')"><FileArchive/>从本地安装</button>
      <button v-if="market.action==='market.refresh'" @click="perform('market.cancel')">取消</button>
      <button v-else :disabled="!!market.action" aria-label="刷新拓展目录" title="刷新拓展目录" @click="perform('market.refresh')"><RefreshCw/>刷新</button>
    </div>
    <div v-if="market.message" class="market-status row gap" role="status" :class="{negative:market.error}">
      <RefreshCw v-if="market.action" class="spin"/>
      <span class="grow">{{ market.message }}</span>
      <template v-if="market.size">
        <small>{{ formatSize(market.received) }} / {{ formatSize(market.size) }}</small>
        <button @click="perform('market.cancel')">取消</button>
        <progress :max="market.size" :value="market.received" aria-label="拓展下载进度"/>
      </template>
    </div>
    <p v-for="warning in market.warnings" :key="warning" class="negative">{{ warning }}</p>
    <article v-for="item in market.items" :key="item.id" class="extension-item" :data-extension="item.id">
      <div class="extension-icon"><Database v-if="item.id==='db'"/><Puzzle v-else/></div>
      <div class="grow">
        <div class="row gap">
          <h3>{{ item.name }}</h3>
          <small>v{{ item.installed || item.version }}</small>
          <small v-if="item.installed" class="positive">{{ item.running ? '运行中' : '已安装' }}</small>
          <small v-else-if="item.size">{{ formatSize(item.size) }}</small>
        </div>
        <p>{{ item.description }}</p>
        <p v-if="!item.compatible" class="negative">此版本需要 PortBridge {{ item.minHostVersion }} 或更高版本。</p>
        <p v-else-if="item.upgrade">可升级到 {{ item.version }} · {{ formatSize(item.size) }}</p>
      </div>
      <div class="market-controls row gap">
        <button v-if="item.installed" class="icon negative" :disabled="!!market.action || item.running"
          :aria-label="'卸载'+item.name" :title="item.running ? '关闭窗口后可卸载' : '卸载'+item.name" @click="perform('market.remove', undefined, {id:item.id})"><Trash2/></button>
        <button v-if="item.available && item.compatible && (!item.installed || item.upgrade)" class="primary install-extension"
          :disabled="!!market.action || item.running" @click="perform('market.install', undefined, {id:item.id})">
          <Download/>{{ item.installed ? '更新' : '安装' }}
        </button>
        <button v-if="item.canOpen" class="open-extension" :class="{primary:!item.upgrade}"
          :disabled="market.target===item.id || market.action==='market.import'" @click="perform('market.open', undefined, {id:item.id})">
          {{ item.running ? '切换到窗口' : '打开' }}
        </button>
      </div>
    </article>
    <div v-if="!market.action && !market.items.length" class="empty-market">
      <PackageOpen/>
      <h3>暂无可显示的拓展</h3>
      <p>刷新 GitHub 目录，或选择本地的拓展 ZIP 包。</p>
    </div>
  </section>
</template>
