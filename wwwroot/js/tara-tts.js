window.taraTts = {
  _run: 0,
  _bound: false,
  _bindUnload: function () {
    if (this._bound) return;
    this._bound = true;
    const stop = () => this.stop();
    window.addEventListener('beforeunload', stop);
    window.addEventListener('pagehide', stop);
  },
  getSelection: function () {
    return (window.getSelection ? window.getSelection().toString() : '').trim();
  },
  start: function (text, dotNetRef) {
    if (!window.speechSynthesis) {
      if (dotNetRef) dotNetRef.invokeMethodAsync('OnReadAloudEnded').catch(() => {});
      return false;
    }
    this._bindUnload();
    this._run += 1;
    const run = this._run;
    window.speechSynthesis.cancel();

    const u = new SpeechSynthesisUtterance(text);
    u.rate = 1.02;
    const done = () => {
      if (run === this._run && dotNetRef) {
        dotNetRef.invokeMethodAsync('OnReadAloudEnded').catch(() => {});
      }
    };
    u.onend = done;
    u.onerror = done;
    window.speechSynthesis.speak(u);
    return true;
  },
  pause: function () {
    if (window.speechSynthesis && window.speechSynthesis.speaking && !window.speechSynthesis.paused) {
      window.speechSynthesis.pause();
    }
  },
  resume: function () {
    if (window.speechSynthesis && window.speechSynthesis.paused) {
      window.speechSynthesis.resume();
    }
  },
  stop: function () {
    this._run += 1;
    if (window.speechSynthesis) window.speechSynthesis.cancel();
  }
};