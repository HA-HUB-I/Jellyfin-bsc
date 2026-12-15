'use strict';

var BulsatcomConfig = {
    pluginUniqueId: 'f996e2e1-3335-4b39-adf2-417d38b18b6d'
};

function onViewShow() {
    Dashboard.showLoadingMsg();
    var page = this;

    ApiClient.getPluginConfiguration(BulsatcomConfig.pluginUniqueId).then(function (config) {
        page.querySelector("#Username").value = config.Username || '';
        page.querySelector("#Password").value = config.Password || '';
        page.querySelector("#M3uFileName").value = config.M3uFileName || 'bulsatcom.m3u';
        page.querySelector("#EpgFileName").value = config.EpgFileName || 'bulsatcom.xml';
        page.querySelector("#EpgSourceUrl").value = config.EpgSourceUrl || '';
        page.querySelector("#EnableScheduledTask").checked = config.EnableScheduledTask || false;
        page.querySelector("#EnableAutoGuideRefresh").checked = config.EnableAutoGuideRefresh !== false;
        page.querySelector("#UpdateIntervalHours").value = config.UpdateIntervalHours || 12;
        page.querySelector("#ChannelCacheDurationHours").value = config.ChannelCacheDurationHours || 4;

        page.querySelector("#EnableHlsProxy").checked = config.EnableHlsProxy !== false;
        page.querySelector("#EnablePosters").checked = config.EnablePosters !== false;
        page.querySelector("#PosterBudgetMinutes").value = config.PosterBudgetMinutes || 8;
        page.querySelector("#PosterCardCacheMaxMb").value = config.PosterCardCacheMaxMb || 150;
        page.querySelector("#PausePosterLookupDuringPlayback").checked = config.PausePosterLookupDuringPlayback === true;

        Dashboard.hideLoadingMsg();
    });

    loadStats(page);
}

function fmt(iso) {
    return iso ? new Date(iso).toLocaleString('bg-BG') : '-';
}

function loadStats(page) {
    var box = page.querySelector('#bscStats');
    ApiClient.fetch({ url: ApiClient.getUrl('Plugins/Bulsatcom/Status'), type: 'GET', dataType: 'json' }).then(function (s) {
        box.innerHTML =
            '<div>EPG generated: <b>' + fmt(s.epgGenerated) + '</b></div>' +
            '<div>Bulsatcom now/next cache updated: <b>' + fmt(s.scheduleCacheUpdated) + '</b></div>' +
            '<div>Posters: <b>' + s.posterHits + '</b> found, <b>' + s.posterTitlesChecked + '</b> titles checked</div>' +
            '<div>Generated cards: <b>' + s.cardFiles + '</b> files, <b>' + s.cardMegabytes + ' MB</b></div>';
    }, function () {
        box.textContent = 'Status is not available yet.';
    });
}

function onAction(e) {
    var btn = e.target.closest('[data-bsc-action]');
    if (!btn) {
        return;
    }

    var page = btn.closest('.BulsatcomConfigPage');
    var action = btn.getAttribute('data-bsc-action');
    Dashboard.showLoadingMsg();
    ApiClient.fetch({ url: ApiClient.getUrl('Plugins/Bulsatcom/Actions/' + action), type: 'POST' }).then(function () {
        Dashboard.hideLoadingMsg();
        Dashboard.alert('Done: ' + action + (action.indexOf('clear') === 0 ? '' : ' (running in the background)'));
        setTimeout(function () { loadStats(page); }, 1500);
    }, function () {
        Dashboard.hideLoadingMsg();
        Dashboard.alert('Failed: ' + action);
    });
}

function onSubmit(e) {
    Dashboard.showLoadingMsg();
    var form = this;

    ApiClient.getPluginConfiguration(BulsatcomConfig.pluginUniqueId).then(function (config) {
        config.Username = form.querySelector('#Username').value;
        config.Password = form.querySelector('#Password').value;
        config.M3uFileName = form.querySelector('#M3uFileName').value || 'bulsatcom.m3u';
        config.EpgFileName = form.querySelector('#EpgFileName').value || 'bulsatcom.xml';
        config.EpgSourceUrl = form.querySelector('#EpgSourceUrl').value;
        config.EnableScheduledTask = form.querySelector('#EnableScheduledTask').checked;
        config.EnableAutoGuideRefresh = form.querySelector('#EnableAutoGuideRefresh').checked;
        config.UpdateIntervalHours = parseInt(form.querySelector('#UpdateIntervalHours').value) || 12;
        config.ChannelCacheDurationHours = parseInt(form.querySelector('#ChannelCacheDurationHours').value) || 4;

        config.EnableHlsProxy = form.querySelector('#EnableHlsProxy').checked;
        config.EnablePosters = form.querySelector('#EnablePosters').checked;
        config.PosterBudgetMinutes = parseInt(form.querySelector('#PosterBudgetMinutes').value) || 8;
        config.PosterCardCacheMaxMb = parseInt(form.querySelector('#PosterCardCacheMaxMb').value) || 150;
        config.PausePosterLookupDuringPlayback = form.querySelector('#PausePosterLookupDuringPlayback').checked;

        ApiClient.updatePluginConfiguration(BulsatcomConfig.pluginUniqueId, config).then(function (result) {
            Dashboard.processServerConfigurationUpdateResult(result);
        });
    });

    e.preventDefault();
    return false;
}

export default function (view, params) {
    view.querySelector('form').addEventListener('submit', onSubmit);
    view.addEventListener('click', onAction);
    view.addEventListener('viewshow', onViewShow);
}