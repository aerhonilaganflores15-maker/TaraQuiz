window.taraChatFx = {
    scrollBottom: function (el) {
        if (!el) return;
        try {
            el.scrollTop = el.scrollHeight;
        } catch { }
    }
};

window.taraCarousel = {
    update: function (wrap) {
        if (!wrap) return;
        const track = wrap.querySelector('.tc-track');
        if (!track) return;
        const canLeft = track.scrollLeft > 2;
        const canRight = track.scrollLeft + track.clientWidth < track.scrollWidth - 2;
        wrap.setAttribute('data-can-left', canLeft ? '1' : '0');
        wrap.setAttribute('data-can-right', canRight ? '1' : '0');
    },
    scroll: function (btn, dir) {
        const wrap = btn && btn.closest ? btn.closest('.tc-wrap') : null;
        if (!wrap) return;
        const track = wrap.querySelector('.tc-track');
        if (!track) return;
        const step = Math.max(260, Math.round(track.clientWidth * 0.78));
        track.scrollBy({ left: dir * step, behavior: 'smooth' });
        setTimeout(() => window.taraCarousel.update(wrap), 220);
        setTimeout(() => window.taraCarousel.update(wrap), 480);
    }
};