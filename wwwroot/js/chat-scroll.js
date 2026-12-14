window.taraChatFx = {
    scrollBottom: function (el) {
        if (!el) return;
        try {
            el.scrollTop = el.scrollHeight;
        } catch { }
    }
};