'use strict';

export default function (view) {
    var grid = view.querySelector('.bscGrid');
    var genresBox = view.querySelector('.bscGenres');
    var search = view.querySelector('.bscSearch');
    var empty = view.querySelector('.bscEmpty');
    var state = { data: [], genre: '', text: '', jf: {}, timer: null };

    function hhmm(iso) {
        return new Date(iso).toLocaleTimeString('bg-BG', { hour: '2-digit', minute: '2-digit' });
    }

    function esc(s) {
        return String(s == null ? '' : s).replace(/[&<>"]/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c];
        });
    }

    function url(path) {
        return !path ? '' : (/^https?:/.test(path) ? path : ApiClient.getUrl(path));
    }

    function render() {
        var now = Date.now();
        var text = state.text.toLowerCase();
        var list = state.data.filter(function (c) {
            if (state.genre && c.genre !== state.genre) { return false; }
            if (!text) { return true; }
            var hay = (c.title + ' ' + (c.now ? c.now.title : '') + ' ' + (c.next ? c.next.title : '')).toLowerCase();
            return hay.indexOf(text) >= 0;
        });

        grid.innerHTML = list.map(function (c) {
            var n = c.now, x = c.next, pct = 0;
            if (n) { pct = Math.max(0, Math.min(100, (now - Date.parse(n.start)) / (Date.parse(n.stop) - Date.parse(n.start)) * 100)); }
            var poster = n && n.poster ? 'background-image:url(\'' + esc(url(n.poster)) + '\')' : '';
            return '<div class="bscCard" data-id="' + esc(c.id) + '">' +
                '<div class="bscPoster" style="' + poster + '" data-open="1"></div>' +
                '<div class="bscBody">' +
                '<div class="bscHead">' + (c.logo ? '<img src="' + esc(url(c.logo)) + '" alt="">' : '') +
                '<span><b>' + esc(c.title) + '</b> <span class="bscNum">' + esc(c.number || '') + '</span></span></div>' +
                (n ? '<div class="bscNowT" data-open="1">' + esc(n.title) + '</div>' +
                    '<div class="bscTime">' + hhmm(n.start) + ' - ' + hhmm(n.stop) + '</div>' +
                    '<div class="bscProg"><div style="width:' + pct + '%"></div></div>'
                    : '<div class="bscTime">Няма данни за програмата</div>') +
                (x ? '<div class="bscNext">Следва ' + hhmm(x.start) + ' · ' + esc(x.title) + '</div>' : '') +
                '<div class="bscBtns"><a data-open="1">▶ Гледай</a><a data-sched="1">Програма</a></div>' +
                '</div></div>';
        }).join('');
        empty.hidden = list.length > 0;
    }

    function renderGenres() {
        var set = {};
        state.data.forEach(function (c) { if (c.genre) { set[c.genre] = (set[c.genre] || 0) + 1; } });
        var html = '<span class="bscChip' + (state.genre ? '' : ' active') + '" data-genre="">Всички</span>';
        Object.keys(set).sort().forEach(function (g) {
            html += '<span class="bscChip' + (state.genre === g ? ' active' : '') + '" data-genre="' + esc(g) + '">' + esc(g) + '</span>';
        });
        genresBox.innerHTML = html;
    }

    function load() {
        return ApiClient.fetch({ url: ApiClient.getUrl('Plugins/Bulsatcom/NowNext'), type: 'GET', dataType: 'json' }).then(function (d) {
            state.data = d.channels || [];
            renderGenres();
            render();
        });
    }

    function loadJellyfinChannels() {
        return ApiClient.getLiveTvChannels({ UserId: ApiClient.getCurrentUserId(), Limit: 1000, EnableImages: false }).then(function (r) {
            (r.Items || []).forEach(function (it) { if (it.Number) { state.jf[String(it.Number)] = it.Id; } });
        });
    }

    function open(card) {
        var ch = state.data.filter(function (c) { return c.id === card.getAttribute('data-id'); })[0];
        var id = ch && state.jf[String(ch.number)];
        if (id) {
            Dashboard.navigate('details?id=' + id);
        } else {
            Dashboard.alert('Каналът още не е в Live TV. Опреснете справочника.');
        }
    }

    function toggleSchedule(card) {
        var next = card.nextElementSibling;
        if (next && next.classList.contains('bscSched')) { next.remove(); return; }
        var id = card.getAttribute('data-id');
        ApiClient.fetch({ url: ApiClient.getUrl('Plugins/Bulsatcom/Schedule?channel=' + encodeURIComponent(id) + '&hours=24'), type: 'GET', dataType: 'json' }).then(function (d) {
            var now = Date.now();
            var box = document.createElement('div');
            box.className = 'bscSched';
            box.innerHTML = (d.items || []).map(function (p) {
                var live = Date.parse(p.start) <= now && now < Date.parse(p.stop);
                return '<div' + (live ? ' style="color:#00a4dc"' : '') + '><b>' + hhmm(p.start) + '</b><span>' + esc(p.title) + '</span></div>';
            }).join('') || 'Няма програма.';
            card.insertAdjacentElement('afterend', box);
        });
    }

    grid.addEventListener('click', function (e) {
        var card = e.target.closest('.bscCard');
        if (!card) { return; }
        if (e.target.closest('[data-sched]')) { toggleSchedule(card); } else { open(card); }
    });
    genresBox.addEventListener('click', function (e) {
        var chip = e.target.closest('.bscChip');
        if (!chip) { return; }
        state.genre = chip.getAttribute('data-genre');
        renderGenres();
        render();
    });
    search.addEventListener('input', function () { state.text = search.value; render(); });

    view.addEventListener('viewshow', function () {
        Dashboard.showLoadingMsg();
        Promise.all([loadJellyfinChannels(), load()]).then(Dashboard.hideLoadingMsg, Dashboard.hideLoadingMsg);
        state.timer = setInterval(function () { load(); }, 60000);
    });
    view.addEventListener('viewhide', function () { clearInterval(state.timer); });
}
