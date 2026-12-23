// XamlR designer JS module. The components load it with import(), so hosts need no <script> tag.
// Selects a line in a textarea and scrolls it into view, which Blazor cannot do without JS.
export function selectLine(textarea, line, column) {
    if (!textarea || typeof textarea.value !== "string") { return; }
    const lines = textarea.value.split("\n");
    const index = Math.max(0, Math.min(lines.length - 1, line - 1));
    let start = 0;
    for (let i = 0; i < index; i++) { start += lines[i].length + 1; }
    const end = start + lines[index].length;
    const caret = column > 0 ? Math.min(end, start + column - 1) : start;
    textarea.focus();
    textarea.setSelectionRange(caret, end);
    const lineHeight = parseFloat(getComputedStyle(textarea).lineHeight) || 18;
    textarea.scrollTop = Math.max(0, index * lineHeight - textarea.clientHeight / 3);
}
