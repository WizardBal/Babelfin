/* Babelfin shared UI module. ES2017 classic script. */
(function (global) {
    'use strict';

    if (global.BabelfinUI) {
        return;
    }
    if (!global._bfUi) {
        global._bfUi = {};
    }
    const U = global._bfUi;

    // ----- Styles (scoped; the variables fall back to Jellyfin's theme) -----

    const CSS = [
        '.bfui{--bfx-text:var(--bf-text,var(--jf-palette-text-primary,#eee));--bfx-dim:var(--bf-dim,var(--jf-palette-text-secondary,rgba(255,255,255,.66)));',
        '--bfx-accent:var(--bf-accent,var(--jf-palette-primary-main,#00a4dc));--bfx-accent-fill:var(--bf-accent-fill,#0076a3);--bfx-surface:var(--bf-surface,rgba(255,255,255,.04));--bfx-surface2:var(--bf-surface-2,rgba(255,255,255,.08));',
        '--bfx-border:var(--bf-border,rgba(255,255,255,.14));--bfx-danger:var(--bf-danger,#ff6b6b);--bfx-warn:var(--bf-warn,#f0b400);--bfx-radius:var(--bf-radius,8px);',
        '--bfx-panel:var(--bf-panel,var(--jf-palette-background-paper,#1c1c1c));color:var(--bfx-text);line-height:1.4;box-sizing:border-box}',
        '.bfui *,.bfui *::before,.bfui *::after{box-sizing:border-box}',
        '.bfui-help{color:var(--bfx-dim);font-size:.88em;margin-top:.25em}',
        '.bfui-field-error{color:var(--bfx-danger);font-size:.9em;margin-top:.25em}',
        '.bfui-lock{flex:0 0 auto;vertical-align:-.12em;color:var(--bfx-dim)}',
        '.bfui-row{display:flex;flex-wrap:wrap;align-items:center;gap:.35em 1em;padding:.55em 0;border-top:1px solid var(--bfx-border)}',
        '.bfui-row:first-child{border-top:0}.bfui-row-head{flex:1 1 14em;min-width:0;display:flex;align-items:center;gap:.1em}',
        '.bfui-row-label{min-width:0;display:inline-flex;gap:.35em;align-items:center}',
        '.bfui-row>.bfui-select{flex:0 1 auto;min-width:0;max-width:100%}',
        '.bfui-row>.bfui-help,.bfui-row>.bfui-field-error,.bfui-row-extra{flex:1 1 100%;margin-top:0}.bfui-row-extra:empty{display:none}',
        '.bfui-table-wrap{max-width:100%}.bfui-table{width:100%;border-collapse:collapse;table-layout:auto}',
        '.bfui-table th,.bfui-table td{text-align:start;vertical-align:top;padding:.45em .5em;border-top:1px solid var(--bfx-border)}',
        '.bfui-table thead th{border-top:0;font-size:.8em;text-transform:uppercase;letter-spacing:.05em;color:var(--bfx-dim);font-weight:600}',
        '.bfui-table-name{width:26%;font-weight:600;overflow-wrap:anywhere;padding-top:.85em!important}.bfui-table-all .bfui-table-name{color:var(--bfx-text)}',
        '.bfui-table .bfui-select{width:100%;min-width:0}.bfui-table-cell{min-width:9em}',
        '.bfui-table-help{margin-top:.35em}.bfui-table-wrap>.bfui-table+.bfui-table-help{margin-top:.6em}.bfui-picker-option{overflow-wrap:anywhere}',
        '@media (max-width:600px){.bfui-table,.bfui-table tbody,.bfui-table tr,.bfui-table th,.bfui-table td{display:block;width:100%}',
        '.bfui-table thead{position:absolute;width:1px;height:1px;overflow:hidden;clip:rect(0 0 0 0)}.bfui-table tr{padding:.5em 0;border-top:1px solid var(--bfx-border)}',
        '.bfui-table tr:first-child{border-top:0}.bfui-table th,.bfui-table td{border-top:0;padding:.2em 0}.bfui-table-name{padding-top:.2em!important}.bfui-table-cell{min-width:0}',
        '.bfui-table td[data-label]::before{content:attr(data-label);display:block;font-size:.75em;text-transform:uppercase;letter-spacing:.06em;color:var(--bfx-dim);margin:.25em 0 .15em}}',
        '.bfui-has-error{box-shadow:inset 3px 0 0 var(--bfx-danger);padding-left:.6em}',
        '.bfui-select,.bfui-input{font:inherit;color:var(--bfx-text);background:var(--bfx-surface2);border:1px solid var(--bfx-border);border-radius:calc(var(--bfx-radius)*.75);padding:.45em .6em;min-height:2.4em;max-width:100%}',
        '.bfui-select option,.bfui-select optgroup{background:var(--bfx-panel);color:var(--bfx-text)}.bfui-select optgroup{color:var(--bfx-dim)}.bfui-input{width:100%}',
        '.bfui-btn{font:inherit;color:var(--bfx-text);background:var(--bfx-surface2);border:1px solid var(--bfx-border);border-radius:calc(var(--bfx-radius)*.75);padding:.45em .9em;min-height:2.4em;cursor:pointer}',
        '.bfui-btn:hover:not([disabled]){background:rgba(255,255,255,.14)}.bfui-btn-primary,.bfui-btn-primary:hover:not([disabled]){background:var(--bfx-accent-fill);border-color:transparent;color:#fff}',
        '.bfui-btn-danger,.bfui-btn-danger:hover:not([disabled]){background:var(--bfx-danger);border-color:transparent;color:#111}.bfui-btn[disabled],.bfui-icon-btn[disabled]{opacity:.4;cursor:default}',
        '.bfui-icon-btn{font:inherit;color:var(--bfx-text);background:transparent;border:1px solid transparent;border-radius:6px;min-width:2.2em;min-height:2.2em;cursor:pointer}',
        '.bfui-icon-btn:hover:not([disabled]){background:var(--bfx-surface2)}',
        '.bfui :focus-visible{outline:2px solid var(--bfx-accent);outline-offset:2px}',
        '.bfui-list{list-style:none;margin:.2em 0;padding:0}',
        '.bfui-list-item{display:flex;align-items:center;gap:.4em;padding:.25em .4em;margin:.2em 0;background:var(--bfx-surface);border:1px solid var(--bfx-border);border-radius:var(--bfx-radius)}',
        '.bfui-list-content{flex:1 1 auto;min-width:0}.bfui-list-actions{display:flex;flex:0 0 auto}.bfui-list-add{margin-top:.35em}',
        '.bfui-empty{color:var(--bfx-dim);font-style:italic;margin:.25em 0}',
        '.bfui-lang{display:inline-flex;gap:.5em;align-items:center;flex-wrap:wrap}',
        '.bfui-badge{display:inline-block;font-size:.75em;padding:.1em .5em;border-radius:1em;background:var(--bfx-surface2);color:var(--bfx-dim);white-space:nowrap}',
        '.bfui-badge-warn{background:rgba(240,180,0,.18);color:var(--bfx-warn)}',
        '.bfui-picker{position:relative;margin-top:.3em}',
        '.bfui-picker-list{list-style:none;margin:.2em 0 0;padding:.2em;max-height:16em;overflow:auto;background:var(--bfx-panel);border:1px solid var(--bfx-border);border-radius:var(--bfx-radius)}',
        '.bfui-picker-group{padding:.4em .5em .1em;font-size:.78em;text-transform:uppercase;letter-spacing:.05em;color:var(--bfx-dim)}',
        '.bfui-picker-option{display:flex;flex-wrap:wrap;gap:.1em .6em;padding:.45em .6em;border-radius:6px;cursor:pointer}',
        '.bfui-picker-option:hover,.bfui-picker-option.bfui-active{background:var(--bfx-surface2)}.bfui-picker-option.bfui-active{box-shadow:inset 3px 0 0 var(--bfx-accent)}',
        '.bfui-picker-secondary{color:var(--bfx-dim);font-size:.85em}.bfui-chooser-wrap{display:inline-flex;flex-direction:column;max-width:100%}',
        '.bfui-chooser.bfui-missing{border-style:dashed;color:var(--bfx-warn)}.bfui-chooser-picker{min-width:min(22em,80vw)}',
        '.bfui-switch-label{display:inline-flex;align-items:center;gap:.55em;cursor:pointer;min-height:2.2em}',
        '.bfui-switch-line{display:flex;align-items:center;gap:.2em;flex-wrap:wrap}',
        '.bfui-info-wrap{display:inline-flex;align-items:center;flex:0 0 auto}',
        '.bfui-info{display:inline-flex;align-items:center;justify-content:center;width:28px;height:28px;margin:-4px 0;padding:0;border:0;border-radius:50%;background:transparent;color:var(--bfx-dim,rgba(255,255,255,.66));cursor:help;font:inherit}',
        '.bfui-info-mark{display:inline-flex;align-items:center;justify-content:center;width:17px;height:17px;border:1.5px solid currentColor;border-radius:50%;font:700 11px/1 Georgia,"Times New Roman",serif;font-style:italic}',
        '.bfui-info:hover,.bfui-info[aria-expanded=true]{color:var(--bfx-accent,#00a4dc)}.bfui-info:focus-visible{outline:2px solid var(--bfx-accent,#00a4dc);outline-offset:1px}',
        '.bfui-tip{position:fixed;z-index:2147483000;display:block;width:max-content;max-width:min(24rem,calc(100vw - 16px));padding:.6em .8em;border:1px solid rgba(255,255,255,.18);border-radius:8px;background:#262626;color:#eee;box-shadow:0 8px 24px rgba(0,0,0,.5);font-size:14px;font-weight:400;font-style:normal;line-height:1.45;text-align:start;text-transform:none;letter-spacing:normal;white-space:pre-line;pointer-events:none}',
        '.bfui-tip[hidden]{display:none!important}',
        '.bfui-switch-input{position:absolute;opacity:0;width:1px;height:1px}',
        '.bfui-switch-track{position:relative;flex:0 0 auto;width:2.4em;height:1.35em;border-radius:1em;background:rgba(255,255,255,.22);transition:background .15s}',
        '.bfui-switch-track::after{content:"";position:absolute;top:.15em;left:.15em;width:1.05em;height:1.05em;border-radius:50%;background:#fff;transition:transform .15s}',
        '.bfui-switch-input:checked+.bfui-switch-track{background:var(--bfx-accent)}.bfui-switch-input:checked+.bfui-switch-track::after{transform:translateX(1.05em)}',
        '.bfui-switch-input:focus-visible+.bfui-switch-track{outline:2px solid var(--bfx-accent);outline-offset:2px}.bfui-switch-input:disabled+.bfui-switch-track{opacity:.4}',
        '[dir=rtl] .bfui-switch-input:checked+.bfui-switch-track::after{transform:translateX(-1.05em)}[dir=rtl] .bfui-switch-track::after{left:auto;right:.15em}',
        '.bfui-results{list-style:none;padding:0;margin:.3em 0}',
        '.bfui-result{display:flex;width:100%;gap:.6em;justify-content:space-between;align-items:center;text-align:start;font:inherit;color:var(--bfx-text);background:var(--bfx-surface);border:1px solid var(--bfx-border);border-radius:var(--bfx-radius);padding:.55em .7em;margin:.2em 0;cursor:pointer}',
        '.bfui-result:hover{background:var(--bfx-surface2)}.bfui-result-name{min-width:0;overflow-wrap:anywhere}',
        '.bfui-overlay{position:fixed;inset:0;z-index:1000002;background:rgba(0,0,0,.6);display:flex;align-items:center;justify-content:center;padding:1em}',
        '.bfui-dialog{background:var(--bfx-panel);color:var(--bfx-text);border:1px solid var(--bfx-border);border-radius:calc(var(--bfx-radius)*1.5);padding:1.2em 1.3em;max-width:30em;width:100%;box-shadow:0 20px 50px rgba(0,0,0,.6)}',
        '.bfui-dialog-title{margin:0 0 .5em;font-size:1.2em}.bfui-dialog-message{margin:0 0 1.2em;white-space:pre-line}.bfui-dialog-actions{display:flex;justify-content:flex-end;gap:.6em;flex-wrap:wrap}',
        '.bfui-toasts{position:fixed;z-index:1000003;left:50%;bottom:1.2em;transform:translateX(-50%);display:flex;flex-direction:column;gap:.5em;align-items:center;pointer-events:none;width:max-content;max-width:calc(100vw - 2em)}',
        '.bfui-toast{pointer-events:auto;background:var(--bfx-panel);color:var(--bfx-text);border:1px solid var(--bfx-border);border-left:4px solid var(--bfx-accent);border-radius:var(--bfx-radius);padding:.6em 1em;box-shadow:0 8px 24px rgba(0,0,0,.5)}',
        '.bfui-toast-error{border-left-color:var(--bfx-danger)}',
        '.bfui-mode{display:flex;width:100%;max-width:36em;margin:0 0 .8em;padding:.25em;gap:.25em;background:var(--bfx-surface2);border:1px solid var(--bfx-border);border-radius:calc(var(--bfx-radius)*1.25)}',
        '.bfui-mode-option{flex:1 1 0;min-width:0;min-height:max(2.75em,44px);margin:0;padding:.45em .7em;font:inherit;font-weight:600;line-height:1.25;color:var(--bfx-dim);background:transparent;border:1px solid transparent;border-radius:var(--bfx-radius);cursor:pointer;text-align:center;overflow-wrap:anywhere}',
        '.bfui-mode-option:hover:not([aria-checked="true"]){background:rgba(255,255,255,.06);color:var(--bfx-text)}',
        '.bfui-mode-option[aria-checked="true"]{background:var(--bfx-accent-fill);color:#fff;box-shadow:0 1px 3px rgba(0,0,0,.35)}',
        '.bfui .bfui-mode-option:focus-visible{outline:2px solid var(--bfx-text);outline-offset:2px}',
        '@media (forced-colors:active){.bfui-mode-option[aria-checked="true"]{border-color:Highlight;outline:2px solid Highlight}}',
        '.bfui-table-none{margin:.4em 0}',
        '.bfui-table-choice{max-width:100%}.bfui-table-choice .bfui-select{width:100%}',
        '.bfui-choice-line{display:flex;align-items:center;gap:.25em;min-width:0}.bfui-choice-line>.bfui-select{flex:1 1 auto;min-width:0}',
        '.bfui-genres{margin-top:1em}.bfui-genres h3{font-size:1em;margin:.5em 0}.bfui-genres-actions,.bfui-genres-picker{display:flex;flex-wrap:wrap;gap:.35em;align-items:center}.bfui-genres-picker{margin-top:.5em}',
        // The overrides table: plain text cells in the table's own look and stacking; the narrow-screen rules above apply to it too.
        '.bfui-overrides-name{width:32%;font-weight:600;overflow-wrap:anywhere}.bfui-overrides-title{display:block}',
        '.bfui-overrides-note{display:block;margin-top:.15em;font-size:.85em;font-weight:400;color:var(--bfx-dim)}',
        '.bfui-overrides-cell{overflow-wrap:anywhere}.bfui-overrides-unset{color:var(--bfx-dim)}',
        '.bfui-overrides-action{width:1%;white-space:nowrap;text-align:end!important}.bfui-overrides-actions{margin-top:.8em}',
        '@media (max-width:600px){.bfui-overrides-name,.bfui-overrides-action{width:100%}.bfui-overrides-action{text-align:start!important;white-space:normal;padding-top:.45em!important}}',
        '.bfui-disclosure{border-top:1px solid var(--bfx-border)}.bfui-disclosure-heading{margin:0;font-size:1em;font-weight:600}',
        '.bfui-disclosure-button{display:flex;align-items:center;gap:.6em;width:100%;min-height:max(2.75em,44px);margin:0;padding:.55em .25em;font:inherit;font-weight:600;color:var(--bfx-text);background:transparent;border:0;border-radius:6px;text-align:start;cursor:pointer}',
        '.bfui-disclosure-button:hover{background:var(--bfx-surface)}.bfui-disclosure-title{flex:1 1 auto;min-width:0;overflow-wrap:anywhere}',
        '.bfui-disclosure-icon{flex:0 0 auto;width:.5em;height:.5em;margin:0 .2em;border-right:2px solid var(--bfx-dim);border-bottom:2px solid var(--bfx-dim);transform:rotate(-45deg);transition:transform .15s}',
        '.bfui-disclosure-open>.bfui-disclosure-heading .bfui-disclosure-icon{transform:rotate(45deg)}[dir=rtl] .bfui-disclosure:not(.bfui-disclosure-open) .bfui-disclosure-icon{transform:rotate(135deg)}',
        '.bfui-disclosure-body{padding:0 .25em .8em}',
        '@media (prefers-reduced-motion:reduce){.bfui-disclosure-icon{transition:none}}',
        '.bfui-translation-notice{display:block;margin-top:.8em;font-size:.85em;color:inherit;text-decoration:underline;text-underline-offset:.15em}',
        '.bfui-sr{position:absolute;width:1px;height:1px;overflow:hidden;clip:rect(0 0 0 0);white-space:nowrap}',
        '.bfui [hidden],.bfui[hidden]{display:none!important}'
    ].join('\n');

    /** Adds the shared styles once (every builder calls it). */
    function injectStyles() {
        if (typeof document === 'undefined' || document.getElementById('bfui-styles')) {
            return;
        }
        const style = document.createElement('style');
        style.id = 'bfui-styles';
        style.textContent = CSS;
        (document.head || document.documentElement).appendChild(style);
    }

    function styled(fn) {
        return function () {
            injectStyles();
            return fn.apply(this, arguments);
        };
    }
    U.injectStyles = injectStyles;
    U.styled = styled;
})(typeof window !== 'undefined' ? window : this);
