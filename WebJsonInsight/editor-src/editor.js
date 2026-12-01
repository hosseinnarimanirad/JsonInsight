// The Tier editor pane's code editor: CodeMirror 6 with a fold gutter, line numbers and the find
// marks, exposed to Blazor as window.jsonInsightEditor.
//
// Bundled into wwwroot/js/editor.bundle.js by `npm run build` in this folder. The bundle is
// committed, so building the app never needs node; this folder is only for changing the editor.
//
// Deliberately without CodeMirror's history: the pane's undo belongs to the view model
// (JsonEditorVm.UndoText, reached through Ctrl+Z in interop.js), which also sees the text the view
// model writes itself. Two undo stacks over one text would each undo the other's work.

import { EditorState, Compartment, StateEffect, StateField, Annotation, EditorSelection } from '@codemirror/state';
import { EditorView, keymap, lineNumbers, drawSelection, Decoration, highlightActiveLine } from '@codemirror/view';
import { defaultKeymap, indentWithTab } from '@codemirror/commands';
import { foldGutter, foldKeymap, foldedRanges, unfoldEffect, indentOnInput, bracketMatching, indentUnit, syntaxHighlighting, HighlightStyle } from '@codemirror/language';
import { json } from '@codemirror/lang-json';
import { tags } from '@lezer/highlight';

// Marks a change that came from .NET, so it is not echoed back as typing.
const fromHost = Annotation.define();

// ------------------------------------------------------------------ find marks

const setMatches = StateEffect.define();

const matchField = StateField.define({
    create: () => Decoration.none,
    update(marks, tr) {
        marks = marks.map(tr.changes);
        for (const effect of tr.effects) {
            if (effect.is(setMatches)) {
                marks = effect.value;
            }
        }
        return marks;
    },
    provide: f => EditorView.decorations.from(f),
});

const softMark = Decoration.mark({ class: 'cm-find' });
const currentMark = Decoration.mark({ class: 'cm-find cm-find-current' });

function buildMarks(doc, starts, length, current) {
    if (!length || !starts || starts.length === 0) {
        return Decoration.none;
    }

    const ranges = [];
    for (let i = 0; i < starts.length; i++) {
        const from = starts[i];
        const to = from + length;
        if (from < 0 || to > doc.length) {
            // The text moved under a stale list; the next update brings the right one.
            break;
        }
        ranges.push((i === current ? currentMark : softMark).range(from, to));
    }

    return Decoration.set(ranges, true);
}

// ------------------------------------------------------------------ look

// Colours come from the app's own CSS variables, so the light/dark switch repaints the editor too.
const theme = EditorView.theme({
    '&': {
        flex: '1',
        minHeight: '0',
        height: '100%',
        backgroundColor: 'var(--brush-surface)',
        color: 'var(--brush-text)',
        fontSize: 'var(--font-size-small)',
    },
    '&.cm-focused': { outline: 'none' },
    '.cm-scroller': { fontFamily: 'var(--font-mono)', lineHeight: '1.5', overflow: 'auto' },
    '.cm-content': { padding: '10px 0', caretColor: 'var(--brush-text)' },
    '.cm-cursor': { borderLeftColor: 'var(--brush-text)' },
    '.cm-gutters': {
        backgroundColor: 'var(--brush-surface-alt)',
        color: 'var(--brush-text-tertiary)',
        borderRight: '1px solid var(--brush-border-subtle)',
    },
    '.cm-foldGutter .cm-gutterElement': { cursor: 'pointer', padding: '0 4px' },
    '.cm-foldGutter .cm-gutterElement:hover': { color: 'var(--brush-text)' },
    '.cm-foldPlaceholder': {
        backgroundColor: 'var(--brush-hover)',
        border: '1px solid var(--brush-border)',
        color: 'var(--brush-text-secondary)',
        borderRadius: '3px',
        padding: '0 4px',
        margin: '0 2px',
    },
    '.cm-activeLine': { backgroundColor: 'transparent' },
    '&.cm-focused .cm-activeLine': { backgroundColor: 'var(--brush-hover)' },
    '&.cm-focused > .cm-scroller > .cm-selectionLayer .cm-selectionBackground, .cm-selectionBackground':
        { backgroundColor: 'var(--brush-selected)' },
    '.cm-matchingBracket': { backgroundColor: 'var(--brush-accent-soft)', outline: '1px solid var(--brush-accent)' },
    '.cm-find': { backgroundColor: 'var(--brush-find-soft)', borderRadius: '2px' },
    '.cm-find-current': { backgroundColor: 'var(--brush-find)' },
    '&.readonly': { backgroundColor: 'var(--brush-surface-alt)' },
    '&.readonly .cm-content': { color: 'var(--brush-text-secondary)' },
});

// Syntax colours. The json() language already parses the text - that is what the fold gutter
// reads - but without a highlight style every token stayed the one text colour. Keys, strings,
// numbers and the three literals each get their own; the same five tokens colour the WPF pane
// (JsonColorizer), so a key is the same blue in both apps.
const jsonColours = HighlightStyle.define([
    { tag: tags.propertyName, color: 'var(--brush-json-key)' },
    { tag: tags.string, color: 'var(--brush-json-string)' },
    { tag: tags.number, color: 'var(--brush-json-number)' },
    { tag: [tags.bool, tags.null], color: 'var(--brush-json-keyword)' },
    { tag: [tags.separator, tags.squareBracket, tags.brace], color: 'var(--brush-json-punctuation)' },
]);

// ------------------------------------------------------------------ the API Blazor calls

const readOnly = new Compartment();
const wrapping = new Compartment();

function readOnlyExtension(on) {
    return [EditorState.readOnly.of(on), EditorView.editable.of(!on), EditorView.editorAttributes.of({ class: on ? 'readonly' : '' })];
}

function wrapExtension(on) {
    return on ? EditorView.lineWrapping : [];
}

window.jsonInsightEditor = {

    // Builds the editor inside host. Changes typed by the user go to dotNetRef.OnEditorInput.
    create(host, dotNetRef, text, isReadOnly, wrap) {
        if (!host) {
            return;
        }

        if (host._cm) {
            host._cm.destroy();
        }

        const view = new EditorView({
            parent: host,
            state: EditorState.create({
                doc: text || '',
                extensions: [
                    lineNumbers(),
                    foldGutter({ openText: '▾', closedText: '▸' }),
                    drawSelection(),
                    highlightActiveLine(),
                    indentOnInput(),
                    bracketMatching(),
                    indentUnit.of('  '),
                    EditorState.tabSize.of(2),
                    json(),
                    syntaxHighlighting(jsonColours),
                    keymap.of([...foldKeymap, ...defaultKeymap, indentWithTab]),
                    matchField,
                    theme,
                    readOnly.of(readOnlyExtension(!!isReadOnly)),
                    wrapping.of(wrapExtension(!!wrap)),
                    EditorView.contentAttributes.of({ spellcheck: 'false', 'aria-label': 'JSON of the selected node' }),
                    EditorView.updateListener.of(update => {
                        if (update.docChanged && !update.transactions.some(t => t.annotation(fromHost))) {
                            dotNetRef.invokeMethodAsync('OnEditorInput', update.state.doc.toString());
                        }
                    }),
                ],
            }),
        });

        host._cm = view;
    },

    destroy(host) {
        if (host && host._cm) {
            host._cm.destroy();
            host._cm = null;
        }
    },

    // Shows text from .NET. A new node opens unfolded at the top; the same node keeps its folds
    // where they still fit and keeps the caret where it was.
    setText(host, text, newNode) {
        const view = host && host._cm;
        if (!view) {
            return;
        }

        text = text || '';
        const current = view.state.doc.toString();
        if (current === text && !newNode) {
            return;
        }

        const head = Math.min(view.state.selection.main.head, text.length);
        const effects = [];

        if (newNode) {
            // Every fold of the old node goes; the new node opens with all sections showing.
            foldedRanges(view.state).between(0, view.state.doc.length, (from, to) => {
                effects.push(unfoldEffect.of({ from, to }));
            });
        }

        view.dispatch({
            changes: current === text ? undefined : { from: 0, to: view.state.doc.length, insert: text },
            selection: EditorSelection.cursor(newNode ? 0 : head),
            effects,
            annotations: fromHost.of(true),
            scrollIntoView: !!newNode,
        });
    },

    setReadOnly(host, on) {
        const view = host && host._cm;
        view?.dispatch({ effects: readOnly.reconfigure(readOnlyExtension(!!on)) });
    },

    setWrap(host, on) {
        const view = host && host._cm;
        view?.dispatch({ effects: wrapping.reconfigure(wrapExtension(!!on)) });
    },

    // Every find match soft, the one Enter is on strong.
    setMatches(host, starts, length, current) {
        const view = host && host._cm;
        if (!view) {
            return;
        }

        view.dispatch({ effects: setMatches.of(buildMarks(view.state.doc, starts, length, current)) });
    },

    // Selects a match and puts it on screen without taking focus, so the find box keeps the caret
    // and the next Enter finds the next match. A match inside a collapsed section opens it first.
    reveal(host, start, length) {
        const view = host && host._cm;
        if (!view || start < 0 || start + length > view.state.doc.length) {
            return;
        }

        const effects = [];
        foldedRanges(view.state).between(start, start + length, (from, to) => {
            effects.push(unfoldEffect.of({ from, to }));
        });
        effects.push(EditorView.scrollIntoView(start, { y: 'center' }));

        view.dispatch({ selection: EditorSelection.single(start, start + length), effects });
    },

    // Where the caret is, for find's idea of "here".
    caret(host) {
        const view = host && host._cm;
        return view ? view.state.selection.main.head : 0;
    },

    focus(host) {
        host?._cm?.focus();
    },
};
