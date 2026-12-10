namespace PageAssay;

// What the steps run on an element, in the isolated world.
internal static class StepScripts
{
    private const string Seen =
        "const seen = (e) => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0" +
        " && e.checkVisibility({ visibilityProperty: true, opacityProperty: true }); };";

    internal const string IsSeen = "function () { " + Seen + " return seen(this); }";

    // What an element holds, as a person reads it: a field's value (a select's label), otherwise its rendered text.
    internal const string Held =
        """
        function () {
          const squash = (s) => s.replace(/\s+/g, ' ').trim();
          if (this instanceof HTMLSelectElement) return squash([...this.selectedOptions].map((o) => o.label).join(', '));
          if (this instanceof HTMLInputElement || this instanceof HTMLTextAreaElement) return squash(this.value);
          return squash(this.innerText ?? this.textContent ?? '');
        }
        """;

    // Brings the element into view and says where to press it, or why a person could not.
    internal const string Aim =
        """
        function () {
          if (this.matches(':disabled') || this.getAttribute('aria-disabled') === 'true') return { why: 'it is disabled' };
          this.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
          const name = (e) => e.tagName.toLowerCase() + (e.id ? '#' + e.id : e.classList.length ? '.' + e.classList[0] : '');
          const r = [...this.getClientRects()].find((b) => b.width > 0 && b.height > 0) ?? this.getBoundingClientRect();
          const x = r.left + r.width / 2, y = r.top + r.height / 2;
          let hit = document.elementFromPoint(x, y);
          while (hit?.shadowRoot && hit.shadowRoot.elementFromPoint(x, y) && hit.shadowRoot.elementFromPoint(x, y) !== hit) hit = hit.shadowRoot.elementFromPoint(x, y);
          if (!hit) return { why: 'it is outside the window' };
          const label = this.labels ? [...this.labels] : [];
          const within = (e) => { for (let n = hit; n; n = n.parentNode ?? n.host) if (n === e) return true; return false; };
          if (!within(this) && !label.some(within) && !hit.contains(this)) return { why: name(hit) + ' covers it' };
          // A focus ring is drawn outside the box.
          const b = this.getBoundingClientRect(), ring = 8;
          return this.matches('button, a, [role=button], input[type=button], input[type=submit], input[type=reset]') && !this.querySelector('canvas')
            ? { x, y, around: [b.left - ring, b.top - ring, b.right + ring, b.bottom + ring].map(Math.round) } : { x, y };
        }
        """;

    // Readies a field for typing: 'type' when the keyboard should write it, 'done' when the value had to be set (a date, a colour, a
    // range — what a person picks rather than types), or why it cannot be filled.
    internal const string Ready =
        """
        function (text) {
          if (this.matches(':disabled')) return { why: 'it is disabled' };
          if (this.readOnly) return { why: 'it is read-only' };
          const picked = ['date', 'time', 'datetime-local', 'month', 'week', 'color', 'range'];
          if (this instanceof HTMLInputElement && picked.includes(this.type)) {
            this.focus();
            this.value = text;
            if (this.value !== text) return { why: 'it does not take that value' };
            this.dispatchEvent(new Event('input', { bubbles: true }));
            this.dispatchEvent(new Event('change', { bubbles: true }));
            return { how: 'done' };
          }
          const typed = this instanceof HTMLTextAreaElement || this.isContentEditable
            || (this instanceof HTMLInputElement && !['button', 'checkbox', 'file', 'hidden', 'image', 'radio', 'reset', 'submit'].includes(this.type));
          if (!typed) return { why: 'it is not a field that takes text' };
          this.scrollIntoView({ block: 'center', behavior: 'instant' });
          this.focus();
          if (this.isContentEditable) getSelection().selectAllChildren(this); else this.select();
          return { how: 'type' };
        }
        """;

    internal const string Choose =
        """
        function (option) {
          if (!(this instanceof HTMLSelectElement)) return { why: 'it is not a select' };
          if (this.matches(':disabled')) return { why: 'it is disabled' };
          const all = [...this.options];
          const found = all.find((o) => o.label.trim() === option) ?? all.find((o) => o.value === option);
          if (!found) return { why: 'it has no such option' };
          if (found.disabled) return { why: 'that option is disabled' };
          this.focus();
          this.value = found.value;
          found.selected = true;
          this.dispatchEvent(new Event('input', { bubbles: true }));
          this.dispatchEvent(new Event('change', { bubbles: true }));
          return { how: 'done' };
        }
        """;
}
