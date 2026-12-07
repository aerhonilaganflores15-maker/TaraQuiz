// wwwroot/js/onboarding.js
// Runs the step-by-step questions on the /welcome page.
// It starts by itself when the form #onboardingForm is on the page.

let wiredForm = null; // the form we already set up

function setup(form) {
    wiredForm = form;

    const steps = Array.from(form.querySelectorAll(".wz-step"));
    const total = steps.length;
    const skippable = new Set([3, 4, 5]);

    const bar = document.getElementById("wzBar");
    const label = document.getElementById("wzLabel");
    const backBtn = document.getElementById("wzBack");
    const skipBtn = document.getElementById("wzSkip");
    const nextBtn = document.getElementById("wzNext");
    const nicknameInput = document.getElementById("nicknameInput");

    const text = form.dataset; // texts come from the page (so they are in the chosen language)

    const state = {
        step: 1,
        nickname: "",
        level: "",
        grade: "",
        purposes: new Set(),
        interests: new Set(),
        referral: ""
    };

    const field = (name) => form.elements[name];

    function showError(step, message) {
        const el = document.getElementById("wzError" + step);
        if (!el) return;
        el.textContent = message || "";
        el.hidden = !message;
    }

    function render() {
        steps.forEach((section, i) => { section.hidden = i + 1 !== state.step; });

        bar.style.width = (state.step / total) * 100 + "%";
        label.textContent = text.stepPattern
            .replace("{0}", state.step)
            .replace("{1}", total);

        backBtn.hidden = state.step === 1;
        skipBtn.hidden = !skippable.has(state.step);
        nextBtn.textContent = state.step === total ? text.labelFinish : text.labelNext;
    }

    // ---------- Step 1: nickname ----------
    async function checkNickname() {
        const value = nicknameInput.value.trim().replace(/\s+/g, " ");

        if (value.length < 3 || value.length > 20) {
            showError(1, text.errShort);
            return false;
        }
        if (!/^[\p{L}\p{N} ._-]+$/u.test(value)) {
            showError(1, text.errChars);
            return false;
        }

        try {
            const response = await fetch("/welcome/check-nickname?name=" + encodeURIComponent(value));
            if (!response.ok) throw new Error("check failed");
            const result = await response.json();

            if (!result.valid) {
                showError(1, text.errChars);
                return false;
            }
            if (!result.available) {
                showError(1, text.errTaken);
                return false;
            }
        } catch (err) {
            showError(1, text.errCheck);
            return false;
        }

        showError(1, "");
        state.nickname = value;
        return true;
    }

    // ---------- Step 2: level and grade ----------
    const levelButtons = Array.from(form.querySelectorAll("[data-level]"));
    const gradeBox = document.getElementById("gradeBox");
    const gradeGroups = Array.from(form.querySelectorAll("[data-grades-for]"));

    function showGradesFor(level) {
        const hasGrades = gradeGroups.some((g) => g.dataset.gradesFor === level);
        gradeBox.hidden = !hasGrades;
        gradeGroups.forEach((g) => {
            g.hidden = g.dataset.gradesFor !== level;
            g.querySelectorAll("[data-grade]").forEach((b) => b.classList.remove("on"));
        });
    }

    levelButtons.forEach((button) => {
        button.addEventListener("click", () => {
            state.level = button.dataset.level;
            state.grade = "";
            levelButtons.forEach((b) => b.classList.toggle("on", b === button));
            showGradesFor(state.level);
            showError(2, "");
        });
    });

    form.querySelectorAll("[data-grade]").forEach((button) => {
        button.addEventListener("click", () => {
            state.grade = button.dataset.grade;
            form.querySelectorAll("[data-grade]").forEach((b) => b.classList.toggle("on", b === button));
            showError(2, "");
        });
    });

    function checkLevel() {
        if (!state.level) {
            showError(2, text.errLevel);
            return false;
        }
        if (state.level !== "other" && !state.grade) {
            showError(2, text.errGrade);
            return false;
        }
        showError(2, "");
        return true;
    }

    // ---------- Steps 3, 4 and 5: chips ----------
    form.querySelectorAll("[data-multi]").forEach((group) => {
        const set = state[group.dataset.multi];
        group.querySelectorAll("[data-value]").forEach((button) => {
            button.addEventListener("click", () => {
                const value = button.dataset.value;
                if (set.has(value)) set.delete(value); else set.add(value);
                button.classList.toggle("on", set.has(value));
            });
        });
    });

    form.querySelectorAll("[data-single]").forEach((group) => {
        group.querySelectorAll("[data-value]").forEach((button) => {
            button.addEventListener("click", () => {
                const same = state.referral === button.dataset.value;
                state.referral = same ? "" : button.dataset.value;
                group.querySelectorAll("[data-value]").forEach((b) =>
                    b.classList.toggle("on", !same && b === button));
            });
        });
    });

    // ---------- Buttons ----------
    function finish() {
        field("nickname").value = state.nickname;
        field("level").value = state.level;
        field("grade").value = state.grade;
        field("purposes").value = Array.from(state.purposes).join(",");
        field("interests").value = Array.from(state.interests).join(",");
        field("referral").value = state.referral;
        form.submit(); // normal form post to /welcome/complete
    }

    async function goNext() {
        nextBtn.disabled = true;
        try {
            if (state.step === 1 && !(await checkNickname())) return;
            if (state.step === 2 && !checkLevel()) return;

            if (state.step === total) {
                finish();
                return;
            }
            state.step += 1;
            render();
        } finally {
            nextBtn.disabled = false;
        }
    }

    nextBtn.addEventListener("click", goNext);

    backBtn.addEventListener("click", () => {
        if (state.step > 1) {
            state.step -= 1;
            render();
        }
    });

    skipBtn.addEventListener("click", () => {
        // Skipping clears the answers of this step.
        if (state.step === 3) {
            state.purposes.clear();
            form.querySelectorAll('[data-multi="purposes"] .on').forEach((b) => b.classList.remove("on"));
        }
        if (state.step === 4) {
            state.interests.clear();
            form.querySelectorAll('[data-multi="interests"] .on').forEach((b) => b.classList.remove("on"));
        }
        if (state.step === 5) {
            state.referral = "";
            form.querySelectorAll('[data-single="referral"] .on').forEach((b) => b.classList.remove("on"));
            finish();
            return;
        }
        state.step += 1;
        render();
    });

    // Enter key in the nickname box = Next (it should not send the form by itself)
    nicknameInput.addEventListener("keydown", (event) => {
        if (event.key === "Enter") {
            event.preventDefault();
            goNext();
        }
    });
    // Nothing should send the form by accident. finish() uses form.submit(), which skips this rule.
    form.addEventListener("submit", (event) => event.preventDefault());

    render();
    nicknameInput.focus();
}

// The page may be shown by Blazor navigation, so look for the form every half second.
setInterval(() => {
    const form = document.getElementById("onboardingForm");
    if (form && form !== wiredForm) setup(form);
}, 400);
