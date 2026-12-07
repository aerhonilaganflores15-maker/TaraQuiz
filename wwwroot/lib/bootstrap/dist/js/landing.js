// wwwroot/lib/bootstrap/dist/js/landing.js
// The questions come from the page itself (data-slides on #quizCard), so they follow the chosen language.
// The list below is only a backup in case the page does not give any.
const fallbackSlides = [
    {
        q: "What year did the Philippine Revolution against Spanish colonization begin?",
        options: ["1872", "1896", "1898", "1901"],
        answer: 1,
        mistake: null
    },
    {
        q: "Who wrote the novel Noli Me Tangere?",
        options: ["Andrés Bonifacio", "Emilio Aguinaldo", "José Rizal", "Apolinario Mabini"],
        answer: 2,
        mistake: 0
    },
    {
        q: "Where was Philippine independence proclaimed on June 12, 1898?",
        options: ["Malolos", "Kawit, Cavite", "Biak-na-Bato", "Intramuros"],
        answer: 1,
        mistake: null
    },
    {
        q: "Who was the first president of the Philippines?",
        options: ["Manuel Quezon", "Sergio Osmeña", "Emilio Aguinaldo", "José P. Laurel"],
        answer: 2,
        mistake: 0
    },
    {
        q: "Which 1898 treaty transferred the Philippines from Spain to the United States?",
        options: ["Treaty of Tordesillas", "Treaty of Paris", "Treaty of Manila", "Treaty of Versailles"],
        answer: 1,
        mistake: null
    }
];

let slides = fallbackSlides;
let counterPattern = "Question {0} of {1}";

function loadSlidesFromPage() {
    const card = $("quizCard");
    if (!card) return;

    try {
        const parsed = JSON.parse(card.dataset.slides || "[]");
        if (Array.isArray(parsed) && parsed.length > 0) slides = parsed;
    } catch (err) {
        slides = fallbackSlides;
    }

    if (card.dataset.counter) counterPattern = card.dataset.counter;
}

let runId = 0;      // used to cancel an old loop
let running = false;

const wait = (ms) => new Promise((r) => setTimeout(r, ms));
const $ = (id) => document.getElementById(id);

function renderSlide(index) {
    const slide = slides[index];
    $("slideQuestion").textContent = slide.q;
    $("slideCounter").textContent = counterPattern
        .replace("{0}", index + 1)
        .replace("{1}", slides.length);
    $("slideProgress").style.width = `${((index + 1) / slides.length) * 100}%`;

    const box = $("slideOptions");
    box.innerHTML = "";
    slide.options.forEach((text) => {
        const div = document.createElement("div");
        div.className = "quiz-option";
        div.textContent = text;
        box.appendChild(div);
    });
}

async function playSlide(index, myRun) {
    const slide = slides[index];
    const card = $("quizCard");
    if (!card) return;
    const optionEls = () => Array.from($("slideOptions").children);

    renderSlide(index);
    card.classList.remove("fade-out");
    card.classList.add("fade-in");

    await wait(1800);
    if (myRun !== runId) return;

    // Simulate a mistake on some slides
    if (slide.mistake !== null) {
        optionEls()[slide.mistake].classList.add("incorrect");
        const hint = $("hintBtn");
        hint.classList.add("shake");
        await wait(1200);
        if (myRun !== runId) return;
        hint.classList.remove("shake");
        optionEls()[slide.mistake].classList.remove("incorrect");
    }

    optionEls()[slide.answer].classList.add("correct");
    await wait(2200);
    if (myRun !== runId) return;

    $("quizCard").classList.remove("fade-in");
    $("quizCard").classList.add("fade-out");
    await wait(500);
}

async function runSlideshow() {
    if (running) return;
    running = true;
    loadSlidesFromPage();
    const myRun = ++runId;
    let i = 0;
    try {
        while (myRun === runId && $("quizCard")) {
            await playSlide(i, myRun);
            i = (i + 1) % slides.length;
        }
    } catch (err) {
        console.error("Slideshow error:", err);
    } finally {
        running = false;
    }
}

// Starts by itself: checks every half second if the quiz card is on the page
// (also works after Blazor navigation, since the page may be swapped in later)
setInterval(() => {
    if ($("quizCard") && !running) runSlideshow();
}, 500);

export const initSlideshow = runSlideshow;
export function stopSlideshow() { runId++; }
