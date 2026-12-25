(function () {
    let activeRec = null;

    window.tqMicSupported = function () {
        return !!(window.SpeechRecognition || window.webkitSpeechRecognition);
    };

    window.tqToggleMic = function (dotNetRef, lang) {
        if (activeRec) {
            try { activeRec.stop(); } catch (e) { }
            activeRec = null;
            return false;
        }
        const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
        if (!SR) {
            if (dotNetRef) dotNetRef.invokeMethodAsync('OnMicError', 'Voice input is not supported in this browser.');
            return false;
        }
        const rec = new SR();
        rec.lang = lang === 'ph' ? 'fil-PH' : 'en-US';
        rec.interimResults = false;
        rec.maxAlternatives = 1;

        rec.onresult = function (ev) {
            const text = ev.results?.[0]?.[0]?.transcript || '';
            if (text && dotNetRef) dotNetRef.invokeMethodAsync('OnMicResult', text);
        };
        rec.onerror = function (ev) {
            if (dotNetRef) dotNetRef.invokeMethodAsync('OnMicError', ev.error || 'Mic error.');
        };
        rec.onend = function () {
            activeRec = null;
            if (dotNetRef) dotNetRef.invokeMethodAsync('OnMicEnded');
        };

        activeRec = rec;
        rec.start();
        return true;
    };

    window.tqStopMic = function () {
        if (activeRec) {
            try { activeRec.stop(); } catch (e) { }
            activeRec = null;
        }
    };
})();