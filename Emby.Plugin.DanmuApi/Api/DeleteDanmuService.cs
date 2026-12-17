using System;
using System.IO;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;

namespace Emby.Plugin.DanmuApi.Api
{
    [Route("/DanmuApi/DeleteAllDanmu", "POST")]
    [Authenticated]
    public class DeleteAllDanmuRequest
    {
        /// <summary>Root path as seen by the Emby process. When empty,
        /// the saved DanmuLibraryRoot configuration value is used.</summary>
        public string Root { get; set; }
    }

    public class DeleteAllDanmuResponse
    {
        public int DeletedFiles { get; set; }
        public string Root { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// "Delete all danmu" maintenance action behind the button on the
    /// plugin configuration page: recursively deletes every file under
    /// the library root whose file name contains "danmu" or "danmuapi"
    /// (case-insensitive — "danmu" alone already covers "danmuapi").
    /// That matches every sidecar this plugin has ever written
    /// (.danmu.ass, .DanmuApi.ass, .chs[Platform_DanmuApi].ass, .xml).
    /// </summary>
    public class DeleteDanmuService : IService
    {
        private readonly ILogger _logger;

        public DeleteDanmuService(ILogManager logManager)
        {
            _logger = logManager.GetLogger(GetType().ToString());
        }

        public object Post(DeleteAllDanmuRequest request)
        {
            var root = (request != null && !string.IsNullOrEmpty(request.Root)
                ? request.Root
                : Plugin.Instance != null && Plugin.Instance.Configuration != null
                    ? Plugin.Instance.Configuration.DanmuLibraryRoot
                    : string.Empty) ?? string.Empty;
            root = root.Trim();
            if (root.Length == 0)
            {
                return new DeleteAllDanmuResponse { Error = "未填写媒体库根路径" };
            }
            if (!Directory.Exists(root))
            {
                return new DeleteAllDanmuResponse { Root = root, Error = "路径不存在（注意要填 Emby 容器内路径）: " + root };
            }

            var deleted = 0;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*",
                    SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(file);
                    if (name.IndexOf("danmu", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }
                    try
                    {
                        File.Delete(file);
                        deleted++;
                    }
                    catch (Exception ex)
                    {
                        _logger.Info("[DanmuApi] delete-all: cannot delete {0}: {1}",
                            file, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                return new DeleteAllDanmuResponse
                {
                    Root = root,
                    DeletedFiles = deleted,
                    Error = "扫描中断: " + ex.Message
                };
            }

            _logger.Info("[DanmuApi] delete-all: removed {0} danmu files under {1}",
                deleted, root);
            return new DeleteAllDanmuResponse { DeletedFiles = deleted, Root = root };
        }
    }
}
