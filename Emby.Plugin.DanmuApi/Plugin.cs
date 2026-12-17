using System;
using System.Collections.Generic;
using Emby.Plugin.DanmuApi.Configuration;
using Emby.Plugin.DanmuApi.Danmu;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugin.DanmuApi
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public static Plugin Instance { get; private set; }

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public override string Name => "Danmu API";

        public override string Description =>
            "从自建 danmu_api 获取弹幕，生成 ASS 字幕（与 Kodi 弹幕插件同一套数据源和匹配逻辑）";

        public override Guid Id => new Guid("b8e6d1a4-5c2f-4a9d-9e71-3d5f8a2c6b10");

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "danmuapi",
                    DisplayName = "Danmu API 弹幕",
                    MenuIcon = "closed_caption",
                    MenuSection = "server",
                    EnableInMainMenu = true,
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
                },
                new PluginPageInfo
                {
                    Name = "danmuapiJs",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.config.js"
                }
            };
        }

        internal static PluginConfiguration CurrentConfig =>
            Instance != null && Instance.Configuration != null
                ? Instance.Configuration
                : new PluginConfiguration();

        private static NotFoundStore _notFoundStore;

        /// <summary>Shared persistent not-found record
        /// (danmu-not-found.json in the plugin data folder).</summary>
        internal static NotFoundStore NotFound
        {
            get
            {
                if (_notFoundStore == null)
                {
                    string dir = null;
                    try
                    {
                        dir = Instance != null ? Instance.DataFolderPath : null;
                        if (string.IsNullOrEmpty(dir) && Instance != null)
                        {
                            dir = System.IO.Path.GetDirectoryName(
                                Instance.ConfigurationFilePath);
                        }
                    }
                    catch (Exception)
                    {
                        // Fall through to a temp-dir store; skipping
                        // still works for this process run.
                    }
                    if (string.IsNullOrEmpty(dir))
                        dir = System.IO.Path.GetTempPath();
                    _notFoundStore = new NotFoundStore(
                        System.IO.Path.Combine(dir, "danmu-not-found.json"));
                }
                return _notFoundStore;
            }
        }

        internal static AssOptions CreateAssOptions(bool tv = false)
        {
            var config = CurrentConfig;
            return new AssOptions
            {
                FontSize = tv ? config.FontSizeTV : config.FontSize,
                ScrollSeconds = config.ScrollSeconds,
                MaxRows = config.MaxRows,
                AreaPercent = config.AreaPercent,
                OpacityPercent = config.OpacityPercent,
                OffsetSeconds = config.OffsetSeconds
            };
        }

        internal static DanmuService CreateService(Action<string> log)
        {
            var config = CurrentConfig;
            var api = new DanmuApiClient(config.ApiBaseUrl, log);
            return new DanmuService(api, CreateAssOptions(), log);
        }

        /// <summary>Service for the automatic download pipeline
        /// (library queue, scan task, playback prefetch): pacing
        /// mode on, 429/403 reported to the pacing gate, and the
        /// comment-fetch 429 retry waits at least the configured
        /// backoff (default 120 s) instead of the manual path's
        /// 20 s/40 s — unattended work must not keep hammering a
        /// server that just rate-limited us. Manual provider
        /// search/download uses CreateService above and is never
        /// delayed.</summary>
        internal static DanmuService CreateAutomaticService(Action<string> log)
        {
            var service = new DanmuService(
                CreateAutomaticClient(log), CreateAssOptions(), log)
            {
                AutomaticPacing = true
            };
            return service;
        }

        internal static DanmuApiClient CreateClient(Action<string> log)
        {
            return new DanmuApiClient(CurrentConfig.ApiBaseUrl, log);
        }

        internal static DanmuApiClient CreateAutomaticClient(Action<string> log)
        {
            var config = CurrentConfig;
            var backoff = TimeSpan.FromSeconds(
                Math.Max(0, config.RateLimitBackoffSeconds));
            var client = new DanmuApiClient(config.ApiBaseUrl, log)
            {
                RateLimitRetryDelays = new[]
                {
                    TimeSpan.FromSeconds(Math.Max(20, backoff.TotalSeconds)),
                    TimeSpan.FromSeconds(Math.Max(40, backoff.TotalSeconds))
                },
                OnRateLimitStatus = status =>
                {
                    DanmuDownloader.Pace.MarkRateLimited(backoff);
                    if (log != null)
                    {
                        log("danmu_api HTTP " + status +
                            " (rate limit / risk control); automatic " +
                            "downloads pause " + backoff.TotalSeconds +
                            "s before continuing");
                    }
                }
            };
            return client;
        }
    }
}
