window.taraStreakFx = {
    flyFlameToTopPill: function (originId, targetId, updatedText) {
        const origin = document.getElementById(originId);
        const target = document.getElementById(targetId);

        if (!origin || !target) {
            if (target && updatedText) target.textContent = updatedText;
            return;
        }

        const oRect = origin.getBoundingClientRect();
        const tRect = target.getBoundingClientRect();

        // Create GPU-composited flying flame element
        const flyer = document.createElement("div");
        flyer.textContent = "🔥";
        flyer.style.position = "fixed";
        flyer.style.left = (oRect.left + oRect.width / 2 - 22) + "px";
        flyer.style.top = (oRect.top + oRect.height / 2 - 22) + "px";
        flyer.style.width = "44px";
        flyer.style.height = "44px";
        flyer.style.display = "flex";
        flyer.style.alignItems = "center";
        flyer.style.justifyContent = "center";
        flyer.style.fontSize = "2.5rem";
        flyer.style.zIndex = "99999";
        flyer.style.pointerEvents = "none";
        flyer.style.willChange = "transform, opacity";
        flyer.style.filter = "drop-shadow(0 0 18px rgba(249, 115, 22, 0.9))";
        document.body.appendChild(flyer);

        const dx = (tRect.left + 18) - (oRect.left + oRect.width / 2);
        const dy = (tRect.top + tRect.height / 2) - (oRect.top + oRect.height / 2);

        const anim = flyer.animate([
            { transform: "translate3d(0px, 0px, 0) scale(1.25) rotate(-8deg)", opacity: 1 },
            { transform: `translate3d(${dx * 0.45}px, ${dy * 0.55 - 42}px, 0) scale(1.05) rotate(10deg)`, opacity: 1, offset: 0.5 },
            { transform: `translate3d(${dx}px, ${dy}px, 0) scale(0.55) rotate(0deg)`, opacity: 0.95 }
        ], {
            duration: 720,
            easing: "cubic-bezier(0.22, 1, 0.36, 1)",
            fill: "forwards"
        });

        anim.onfinish = function () {
            flyer.remove();
            if (updatedText) {
                target.textContent = updatedText;
            }
            target.classList.remove("tz-streak-landed");
            void target.offsetWidth;
            target.classList.add("tz-streak-landed");
        };
    },

    updatePillText: function (targetId, updatedText) {
        const target = document.getElementById(targetId);
        if (target && updatedText) target.textContent = updatedText;
    }
};