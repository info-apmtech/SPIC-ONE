// Tamil phonetic transliteration ("type amma -> அம்ம") plus an on-screen Tamil keyboard for
// corrections, used by the TamilTextInput component on Pannai Seithi subscriber data entry forms.
// A plain-JS <input> interceptor rather than a Blazor-bound conversion so the browser's native
// caret/selection stays correct while the user is still mid-word.
(function () {
    "use strict";

    // Longest-token-first so multi-letter digraphs (sh, th, ng...) win over their single-letter
    // prefixes. Uppercase variants pick the retroflex/hard counterpart of the same letter.
    const CONSONANTS = [
        ["sh", "ஷ"], ["ch", "ச"], ["th", "த"], ["dh", "த"], ["ph", "ப"], ["bh", "ப"],
        ["kh", "க"], ["gh", "க"], ["ng", "ங"], ["ny", "ஞ"], ["nj", "ஞ"], ["nh", "ந"],
        ["zh", "ழ"], ["rr", "ற"],
        ["L", "ள"], ["N", "ண"], ["T", "ட"], ["R", "ற"],
        ["k", "க"], ["q", "க"], ["g", "க"],
        ["c", "ச"], ["j", "ஜ"],
        ["t", "ட"], ["d", "ட"],
        ["n", "ன"],
        ["p", "ப"], ["b", "ப"], ["f", "ப"],
        ["m", "ம"], ["y", "ய"], ["r", "ர"], ["l", "ல"],
        ["v", "வ"], ["w", "வ"],
        ["s", "ஸ"], ["h", "ஹ"], ["x", "க"]
    ];

    // [romanToken, standaloneGlyph, matraGlyph]. matraGlyph === "" for the inherent "a" (no mark).
    const VOWELS = [
        ["aa", "ஆ", "ா"], ["ii", "ஈ", "ீ"], ["uu", "ஊ", "ூ"], ["ee", "ஏ", "ே"], ["oo", "ஓ", "ோ"],
        ["ai", "ஐ", "ை"], ["au", "ஔ", "ௌ"], ["ou", "ஔ", "ௌ"],
        ["A", "ஆ", "ா"], ["I", "ஈ", "ீ"], ["U", "ஊ", "ூ"], ["E", "ஏ", "ே"], ["O", "ஓ", "ோ"],
        ["a", "அ", ""], ["i", "இ", "ி"], ["u", "உ", "ு"], ["e", "எ", "ெ"], ["o", "ஒ", "ொ"]
    ];

    const PULLI = "்";

    function wordToTamil(word) {
        let i = 0;
        let out = "";
        let pending = null; // base consonant glyph awaiting a following vowel
        const n = word.length;

        function flushPulli() {
            if (pending !== null) { out += pending + PULLI; pending = null; }
        }

        while (i < n) {
            if (pending !== null) {
                const v = VOWELS.find(([tok]) => word.startsWith(tok, i));
                if (v) { out += pending + v[2]; pending = null; i += v[0].length; continue; }
                flushPulli();
            }

            const c = CONSONANTS.find(([tok]) => word.startsWith(tok, i));
            if (c) { pending = c[1]; i += c[0].length; continue; }

            const v = VOWELS.find(([tok]) => word.startsWith(tok, i));
            if (v) { out += v[1]; i += v[0].length; continue; }

            out += word[i];
            i += 1;
        }
        flushPulli();
        return out;
    }

    const _state = new Map(); // element id -> { roman, start, lastLen }

    function notify(el, dotNetRef) {
        el.focus();
        if (dotNetRef) dotNetRef.invokeMethodAsync("OnJsValueChanged", el.value);
    }

    function applyConversion(el, st, dotNetRef) {
        const tamil = wordToTamil(st.roman);
        const value = el.value;
        const caret = el.selectionStart;
        const before = value.slice(0, st.start);
        const after = value.slice(caret);
        el.value = before + tamil + after;
        const newCaret = st.start + tamil.length;
        el.setSelectionRange(newCaret, newCaret);
        st.lastLen = tamil.length;
        notify(el, dotNetRef);
    }

    function onInput(e, el, dotNetRef) {
        const id = el.id;
        let st = _state.get(id);
        const inputType = e.inputType || "";
        const data = e.data;

        if (inputType.indexOf("delete") === 0) {
            if (st && st.roman.length > 0) {
                st.roman = st.roman.slice(0, -1);
                if (st.roman.length === 0) { _state.delete(id); notify(el, dotNetRef); return; }
                applyConversion(el, st, dotNetRef);
            } else {
                _state.delete(id);
                notify(el, dotNetRef);
            }
            return;
        }

        // Anything that isn't plain ASCII letters (space, digits, punctuation, or an already-Tamil
        // native IME composition) commits whatever word was being tracked and passes through as-is.
        if (!data || !/^[A-Za-z]+$/.test(data)) {
            _state.delete(id);
            notify(el, dotNetRef);
            return;
        }

        if (st) {
            const expectedCaret = st.start + st.lastLen + data.length;
            if (el.selectionStart !== expectedCaret) st = null; // caret moved elsewhere - start fresh
        }
        if (!st) {
            st = { roman: "", start: el.selectionStart - data.length, lastLen: 0 };
            _state.set(id, st);
        }
        st.roman += data;
        applyConversion(el, st, dotNetRef);
    }

    function attach(elementId, dotNetRef) {
        const el = document.getElementById(elementId);
        if (!el || el._tamilHandler) return;
        const handler = (e) => onInput(e, el, dotNetRef);
        el.addEventListener("input", handler);
        el._tamilHandler = handler;
    }

    function detach(elementId) {
        const el = document.getElementById(elementId);
        if (el && el._tamilHandler) {
            el.removeEventListener("input", el._tamilHandler);
            delete el._tamilHandler;
        }
        _state.delete(elementId);
    }

    // On-screen keyboard: a tapped consonant key already carries its own pulli (e.g. "க்"); a tapped
    // matra (vowel sign) attaches to the preceding bare consonant by stripping that pulli first.
    function insertKey(elementId, key, isMatra, dotNetRef) {
        const el = document.getElementById(elementId);
        if (!el) return;
        const start = el.selectionStart ?? el.value.length;
        const end = el.selectionEnd ?? start;
        const value = el.value;

        if (isMatra && start === end && start > 0) {
            const chars = Array.from(value.slice(0, start));
            if (chars[chars.length - 1] === PULLI) {
                const newStart = start - 1;
                const merged = value.slice(0, newStart) + key + value.slice(start);
                el.value = merged;
                const pos = newStart + key.length;
                el.setSelectionRange(pos, pos);
                _state.delete(elementId);
                notify(el, dotNetRef);
                return;
            }
        }

        el.value = value.slice(0, start) + key + value.slice(end);
        const pos = start + key.length;
        el.setSelectionRange(pos, pos);
        _state.delete(elementId);
        notify(el, dotNetRef);
    }

    function backspace(elementId, dotNetRef) {
        const el = document.getElementById(elementId);
        if (!el) return;
        const start = el.selectionStart ?? el.value.length;
        const end = el.selectionEnd ?? start;
        const value = el.value;

        if (start !== end) {
            el.value = value.slice(0, start) + value.slice(end);
            el.setSelectionRange(start, start);
        } else if (start > 0) {
            const chars = Array.from(value.slice(0, start));
            chars.pop();
            const newBefore = chars.join("");
            el.value = newBefore + value.slice(start);
            el.setSelectionRange(newBefore.length, newBefore.length);
        }
        _state.delete(elementId);
        notify(el, dotNetRef);
    }

    window.tamilTranslit = { attach, detach, insertKey, backspace, wordToTamil };
})();
