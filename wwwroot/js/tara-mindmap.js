(function () {
    const state = { scale: 1.0, tx: 0, ty: 0, dragging: false, sx: 0, sy: 0, svg: null };

    function apply() {
        const svg = state.svg || document.getElementById('rv-rm-svg');
        if (!svg) return;
        state.svg = svg;
        svg.style.transformOrigin = 'center center';
        svg.style.transform = `translate(${state.tx}px, ${state.ty}px) scale(${state.scale})`;
        const lbl = document.getElementById('rv-rm-zoom');
        if (lbl) lbl.textContent = `${Math.round(state.scale * 100)}%`;
    }

    window.tqScrollTop = function (id) {
        const el = document.getElementById(id);
        if (el) el.scrollTop = 0;
    };

    window.tqMindMapBind = function (vpId, svgId) {
        const vp = document.getElementById(vpId);
        const svg = document.getElementById(svgId);
        if (!vp || !svg) return;
        state.svg = svg;
        if (svg.dataset.mmBound !== '1') {
            svg.dataset.mmBound = '1';
            state.scale = 1.0;
            state.tx = 0;
            state.ty = 0;
        }
        apply();

        if (vp.dataset.mmBound === '1') return;
        vp.dataset.mmBound = '1';

        vp.addEventListener('pointerdown', function (e) {
            if (e.target.closest('.rv-rm-node')) return;
            state.dragging = true;
            state.sx = e.clientX - state.tx;
            state.sy = e.clientY - state.ty;
            vp.setPointerCapture(e.pointerId);
        });
        vp.addEventListener('pointermove', function (e) {
            if (!state.dragging) return;
            state.tx = e.clientX - state.sx;
            state.ty = e.clientY - state.sy;
            apply();
        });
        vp.addEventListener('pointerup', function () { state.dragging = false; });
        vp.addEventListener('pointercancel', function () { state.dragging = false; });
        vp.addEventListener('wheel', function (e) {
            e.preventDefault();
            const delta = e.deltaY < 0 ? 0.1 : -0.1;
            state.scale = Math.min(2.4, Math.max(0.4, state.scale + delta));
            apply();
        }, { passive: false });
    };

    window.tqMindMapZoom = function (dir) {
        if (dir === 'in') state.scale = Math.min(2.4, state.scale + 0.16);
        else if (dir === 'out') state.scale = Math.max(0.4, state.scale - 0.16);
        else { state.scale = 1.0; state.tx = 0; state.ty = 0; }
        apply();
    };
})();