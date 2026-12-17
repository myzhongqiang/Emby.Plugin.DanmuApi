define(['baseView', 'emby-input', 'emby-checkbox', 'emby-button'], function (BaseView) {
    'use strict';

    var pluginUniqueId = 'b8e6d1a4-5c2f-4a9d-9e71-3d5f8a2c6b10';
    var fields = ['ApiBaseUrl', 'DanmuLibraryRoot', 'FontSize', 'FontSizeTV', 'RequestIntervalSeconds', 'RateLimitBackoffSeconds', 'ScanLimitPerRun', 'NotFoundRetryDays', 'LabelAuditHour', 'ScrollSeconds', 'MaxRows', 'AreaPercent', 'OpacityPercent', 'OffsetSeconds'];
    var intFields = ['FontSize', 'FontSizeTV', 'RequestIntervalSeconds', 'RateLimitBackoffSeconds', 'ScanLimitPerRun', 'NotFoundRetryDays', 'LabelAuditHour', 'ScrollSeconds', 'MaxRows', 'AreaPercent', 'OpacityPercent', 'OffsetSeconds'];
    var boolFields = ['PrefetchOnPlayback', 'AutoDownload', 'SaveXml', 'DualDanmuTracks', 'AutoSelectByDevice', 'TvTrackAsDefault', 'ClearDanmuRememberedSelection'];

    function View(view) {
        BaseView.apply(this, arguments);

        view.querySelector('#DeleteAllDanmu').addEventListener('click', function () {
            var root = view.querySelector('#DanmuLibraryRoot').value.trim();
            if (!root) {
                Dashboard.alert('请先填写媒体库根路径（Emby 容器内路径）');
                return;
            }
            if (!confirm('确定要删除 ' + root + ' 下全部文件名含 danmu 的弹幕文件吗？此操作不可恢复。')) {
                return;
            }
            Dashboard.showLoadingMsg();
            ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('DanmuApi/DeleteAllDanmu'),
                data: JSON.stringify({ Root: root }),
                contentType: 'application/json',
                dataType: 'json'
            }).then(function (res) {
                Dashboard.hideLoadingMsg();
                res = res || {};
                var err = res.Error || res.error;
                if (err) {
                    Dashboard.alert(err);
                } else {
                    var n = res.DeletedFiles != null ? res.DeletedFiles : res.deletedFiles;
                    Dashboard.alert('已删除 ' + n + ' 个弹幕文件');
                }
            }, function () {
                Dashboard.hideLoadingMsg();
                Dashboard.alert('删除失败，请查看 Emby 服务器日志');
            });
        });

        view.querySelector('#DanmuApiConfigForm').addEventListener('submit', function (e) {
            e.preventDefault();
            Dashboard.showLoadingMsg();
            ApiClient.getPluginConfiguration(pluginUniqueId).then(function (config) {
                fields.forEach(function (name) {
                    var value = view.querySelector('#' + name).value;
                    if (name === 'LabelAuditHour') {
                        // Blank or invalid = -1 (nightly audit off);
                        // 0 is a real hour (midnight), keep it.
                        var hour = parseInt(value, 10);
                        config[name] = isNaN(hour) ? -1 : hour;
                    } else {
                        config[name] = intFields.indexOf(name) >= 0 ? parseInt(value, 10) || 0 : value;
                    }
                });
                boolFields.forEach(function (name) {
                    config[name] = view.querySelector('#' + name).checked;
                });
                ApiClient.updatePluginConfiguration(pluginUniqueId, config).then(function () {
                    Dashboard.processPluginConfigurationUpdateResult(pluginUniqueId);
                });
            });
            return false;
        });
    }

    Object.assign(View.prototype, BaseView.prototype);

    View.prototype.onResume = function (options) {
        BaseView.prototype.onResume.apply(this, arguments);
        var view = this.view;
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(pluginUniqueId).then(function (config) {
            fields.forEach(function (name) {
                view.querySelector('#' + name).value = config[name];
            });
            boolFields.forEach(function (name) {
                view.querySelector('#' + name).checked = !!config[name];
            });
            Dashboard.hideLoadingMsg();
        });
    };

    return View;
});
