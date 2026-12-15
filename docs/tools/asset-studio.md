---
layout: page
title: AssetStudio
description: Layer-based multi-resolution voxel prefab authoring for LunarRay.
---

<script setup>
import { withBase } from 'vitepress'
const studioUrl = withBase('/tools/AssetStudio.html')
const embedUrl = `${studioUrl}?embed=1`
</script>

<div class="lr-tool-shell">
  <div class="lr-tool-bar">
    <div class="lr-tool-meta">
      <strong>AssetStudio</strong>
      <span>Layer-based voxel prefab editor · exports LunarRay YAML directly</span>
    </div>
    <div class="lr-tool-actions">
      <a class="lr-tool-btn" :href="studioUrl" target="_blank" rel="noopener">
        Open standalone ↗
      </a>
    </div>
  </div>
  <iframe
    class="lr-tool-frame"
    :src="embedUrl"
    title="LunarRay AssetStudio — Voxel Layer Studio"
  />
</div>

::: tip Works offline from disk
AssetStudio is a single self-contained HTML file with no dependencies. You can
also open `tools/AssetStudio.html` in the repository directly in any modern
browser — no server, build step or network needed. Exports are downloaded as
LunarRay YAML you place under `package/Assets/`.
:::

<style scoped>
.lr-tool-shell {
  display: flex;
  flex-direction: column;
  width: 100%;
  height: calc(100dvh - var(--vp-nav-height, 64px));
  min-height: 640px;
  background: #15191f;
  overflow: hidden;
}

.lr-tool-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 8px 16px;
  border-bottom: 1px solid var(--vp-c-divider);
  background: var(--vp-c-bg-soft);
  flex-shrink: 0;
  flex-wrap: wrap;
}

.lr-tool-meta {
  display: flex;
  align-items: baseline;
  gap: 10px;
  flex-wrap: wrap;
  font-size: 13px;
}

.lr-tool-meta span {
  color: var(--vp-c-text-2);
}

.lr-tool-actions {
  display: flex;
  align-items: center;
  gap: 8px;
}

.lr-tool-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 5px 11px;
  border-radius: 6px;
  border: 1px solid var(--vp-c-divider);
  background: var(--vp-c-bg);
  color: var(--vp-c-brand-1);
  font-size: 12px;
  font-weight: 600;
  text-decoration: none;
  transition: border-color 0.15s ease, background-color 0.15s ease;
}

.lr-tool-btn:hover {
  border-color: var(--vp-c-brand-1);
  background: var(--vp-c-bg-elv);
}

.lr-tool-frame {
  flex: 1;
  width: 100%;
  border: 0;
  background: #15191f;
}
</style>
