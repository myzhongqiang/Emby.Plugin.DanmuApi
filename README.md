# Emby.Plugin.DanmuApi

Emby 弹幕插件，数据源是自托管的 [danmu_api](https://github.com/huangxd-/danmu_api)。它把弹幕做成一条 ASS 字幕轨：播放时在线获取、入库时自动下载，字幕菜单里显示成 `chs[Tencent_DanmuApi] (ASS)`，一眼能看出弹幕来自哪个平台。

当前版本 **v0.1.28**，在 Emby Server 4.10（amilys 镜像）实测；早期版本在 4.8.1 验证过。

## 功能

- **播放时在线取弹幕**：注册成 Emby 字幕提供器，字幕搜索里直接选平台下载，在线生成 ASS；播放开始还会自动预取一份到视频目录，目标是播放前几秒内就绪。
- **搜索显示条数**：每个平台名后带弹幕条数（如 `Tencent_DanmuApi（10622条）`），按条数从多到少排，选源不盲选。
- **自动下载选最热门**：入库自动下载和计划任务扫描会评估全部候选源，只下条数最多的那个；同源已下载的弹幕会识别复用，不重复请求。
- **双轨字号（iPad / TV）**：同时生成平板轨（默认字号 60）和电视轨（默认 80），按设备自动选轨，电视轨可设为默认；启动和每日夜间审计会清掉指向弹幕轨的旧字幕记忆选择，避免选错轨。
- **大库扫描控制**：单次扫描最多下载部数（默认 200）、找不到弹幕的跳过天数（默认 30 天）、请求间隔与限流退避（默认间隔 10 秒、触发限流暂停 120 秒），补全存量不打爆上游。
- **显示参数**：字号、滚动时长、最大行数、占用屏幕高度、不透明度、时间偏移；可同时保存原始 XML 弹幕。
- **一键删除全部弹幕**：设置页填媒体库根路径（容器内路径），递归删除文件名含 danmu / danmuapi 的文件。

## 截图

<img src="docs/images/search-counts.svg" width="560" alt="字幕搜索显示各平台条数"> <img src="docs/images/picker-label.svg" width="560" alt="字幕菜单显示平台来源">

<img src="docs/images/auto-download-hottest.svg" width="560" alt="自动下载选条数最多的源"> <img src="docs/images/delete-all.svg" width="560" alt="一键删除全部弹幕">

<img src="docs/images/config.svg" width="420" alt="插件配置页">

## 安装

1. 先部署自托管 danmu_api，拿到带 Token 的基础地址。
2. 把 `Emby.Plugin.DanmuApi.dll` 放进 Emby 的 `plugins` 目录，重启 Emby Server。
3. 打开插件设置「Danmu API 弹幕」，填 danmu_api 基础地址（包含 Token），例如 `http://群晖IP:9321/你的Token`，保存。
4. 播放任意视频，在字幕菜单里选 Danmu API 字幕；或在「计划任务」里跑「扫描媒体库生成弹幕」补全存量。

## 从源码构建

```bash
dotnet build Emby.Plugin.DanmuApi -c Release
```

产物为 `Emby.Plugin.DanmuApi.dll`。`tests/` 下有离线测试程序和 mock danmu_api。

## 说明

- 弹幕文件生成在视频同目录（`.ass` 字幕轨 + 可选 `.xml` 原始弹幕），删除插件不会自动清理这些文件，可用设置页的一键删除。
- danmu_api 对评论接口有每 IP 限流，插件内置请求节奏和 429 退避重试；大库首次扫描建议分批跑。
