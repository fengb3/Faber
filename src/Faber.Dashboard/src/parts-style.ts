import { css } from 'lit';

export const compactStyles = css`
    :host([compact]) { container-type:inline-size; line-height:1.35; font-variant-numeric:tabular-nums }
    :host([compact]) .sections { display:flex; flex-wrap:wrap; align-items:start }
    :host([compact]) .section {
        box-sizing:border-box; flex:1 1 100%; min-width:0; margin:0; padding:.7rem 0; border-top:1px solid var(--line)
    }
    :host([compact]) .section[data-kind=fans] { flex:2 1 12rem }
    :host([compact]) .section[data-kind=lights] { flex:1 1 6rem }
    :host([compact]) .section[data-kind=lights]:has(dl + dl) { flex:2 1 12rem }
    :host([compact]) .section[data-kind=fans]:has(dl:only-child) { flex:1 1 6rem }
    :host([compact]) h2 { font-size:1rem; margin:0 0 .45rem }
    :host([compact]) h2 .warning { font-size:.78rem; font-weight:400 }
    :host([compact]) h3 { font-size:.85rem; color:var(--muted); margin:.2em 0 }
    :host([compact]) p { font-size:.85rem }
    :host([compact]) details { margin:0 0 .55rem; font-size:.8rem; color:var(--muted) }
    :host([compact]) summary { cursor:pointer; padding:.2rem 0 }
    :host([compact]) .section[data-kind=feeders] {
        display:grid; grid-template-columns:minmax(0,auto) minmax(0,1fr); align-items:baseline; gap:.25rem
    }
    :host([compact]) .section[data-kind=feeders] > :not(h2,h3:first-of-type) { grid-column:1/-1 }
    :host([compact]) .section[data-kind=feeders] h3:first-of-type { text-align:end; margin:0 }
    :host([compact]) .section[data-kind=feeders] h2 { margin:0 }
    .zones { display:flex; flex-wrap:wrap; align-items:start }
    .zones > dl { flex:1 1 20%; min-width:min(100%, 4.7rem) }
    .zones > faber-strip { flex:2 1 40%; min-width:min(100%, 5rem) }
    .zones > faber-strip:has(dl:only-child) { flex:1 1 20% }
    faber-strip { display:block; min-width:0; --cell:5rem }
    .viewport { container-type:inline-size; overflow-x:auto; overscroll-behavior-x:contain; scroll-snap-type:x proximity; scrollbar-width:thin }
    .viewport:focus-visible, button:focus-visible, summary:focus-visible { outline:2px solid var(--faber-focus, var(--accent)); outline-offset:-2px }
    .track { display:flex; width:max-content; min-width:100% }
    .track > dl { flex:1 0 auto; width:var(--cell); scroll-snap-align:start }
    /* Fit whole cells where CSS typed arithmetic is available. */
    @supports (width:calc(1px * (1px / 1px))) {
        .track > dl { width:calc(100cqi / max(1, round(down, 100cqi / var(--cell)))) }
    }
    .paging { display:none }
    [overflow] .paging { display:flex; align-items:center; justify-content:center; text-align:center;
        font-size:.77rem; gap:.2rem; color:var(--muted); margin-top:.2rem }
    .paging button { background:var(--faber-surface-muted); color:var(--accent); border:1px solid var(--line);
        border-radius:.4rem; font:inherit; font-size:1.15rem; line-height:1; min-width:2rem; min-height:1.8rem; cursor:pointer }
    :host([compact]) dl {
        position:relative; box-sizing:border-box; border:0; border-radius:0; padding:0 .2rem; text-align:center
    }
    :host([compact]) dl + dl, .zones > faber-strip + dl { border-left:1px solid var(--line) }
    :host([compact]) dt { font-size:.87rem; font-weight:500; color:var(--muted) }
    :host([compact]) dd { font-size:.78rem }
    :host([compact]) dd.primary { font-size:1rem; margin:0; font-weight:650 }
    :host([compact]) dl[data-kind=temperature] dd.primary { font-size:clamp(1.1rem,1.85vw,1.6rem) }
    :host([compact]) :is([data-kind=fans],[data-kind=lights]):has(dl) h2:not(:has(.warning)) {
        position:absolute; width:1px; height:1px; clip-path:inset(50%); overflow:hidden
    }
    :host([compact]) dt svg { background:none; border:0; width:1.15em; height:1.15em; vertical-align:-.2em }
    :host([compact]) dl[data-kind=lights] dd.primary { color:var(--accent) }
    :host([compact]) dl[data-kind=fans], :host([compact]) dl[data-kind=lights] {
        display:flex; align-items:center; justify-content:center; flex-wrap:wrap; column-gap:.35em
    }
    :host([compact]) dl[data-kind=fans] dd.primary { order:1; flex-basis:100% }
    :host([compact]) .stale dd { opacity:.7 }
    [data-kind=fans] faber-strip { --cell:6rem }
    [data-kind=lights] faber-strip { --cell:5.5rem }
    :host([compact]) dl[data-kind=fans] dd.primary { font-size:.78rem; font-weight:400; color:var(--muted) }
    :host([compact]) dl[data-kind=fans] dd:last-child { color:var(--ink); font-weight:650; font-size:.95rem }
    :host([compact]) dl[data-kind=feeders] { padding-top:3.3rem; display:flex; flex-wrap:wrap; justify-content:center; gap:.15rem }
    :host([compact]) dl[data-kind=feeders] :is(dt,dd,.material) { font-size:.88rem; color:var(--ink); font-weight:600 }
    :host([compact]) .key, :host([compact]) .hex, :host([compact]) .loaded .primary {
        position:absolute; width:1px; height:1px; overflow:hidden; clip-path:inset(50%)
    }
    :host([compact]) dl[data-kind=feeders]::before, :host([compact]) .spool {
        position:absolute; left:50%; top:.15rem; transform:translateX(-50%); width:2.6rem; height:2.6rem;
        border-radius:50%; border:2px dashed var(--muted); box-sizing:border-box
    }
    :host([compact]) dl[data-kind=feeders]::before { content:"" }
    :host([compact]) .missing-color { display:block; font-size:.76rem; color:var(--muted) }
    :host([compact]) dl[data-kind=feeders]:not(.empty)::before { content:"?"; border-style:solid;
        display:grid; place-items:center; color:var(--muted) }
    :host([compact]) dl[data-kind=feeders]:has(.spool)::before { display:none }
    :host([compact]) .spool { border:1px solid var(--line); outline:1px solid var(--faber-control-border) }
    :host([compact]) dl:has(.spool)::after {
        content:""; position:absolute; left:50%; top:.15rem; transform:translateX(-50%); width:2.6rem; height:2.6rem;
        border-radius:50%; background:radial-gradient(circle,var(--faber-surface) 19%,#293334 20% 26%,transparent 27%),
            repeating-radial-gradient(circle,transparent 0 1.5px,#0002 1.5px 2px),linear-gradient(125deg,#fff6,transparent 50%,#0003)
    }
    @media (min-height:50rem) {
        @container (min-width:28rem) {
            :host([compact]) .section { padding:clamp(.8rem,2vh,1.45rem) 0 }
            :host([compact]) :is(dt, h2) { margin-bottom:.3rem }
            :host([compact]) dl[data-kind=feeders] { padding-top:4.3rem }
            :host([compact]) dl[data-kind=feeders]::before, :host([compact]) .spool,
            :host([compact]) dl:has(.spool)::after { width:3.5rem; height:3.5rem }
        }
    }
    @container (max-width: 27rem) {
        :host([compact]) dl[data-kind=feeders] { padding-top:2.55rem }
        :host([compact]) dl[data-kind=feeders]::before, :host([compact]) .spool,
        :host([compact]) dl:has(.spool)::after { width:2.15rem; height:2.15rem }
        :host([compact]) dl[data-kind=fans] dd:last-child { font-size:.85rem }
        :host([compact]) .section { padding:.45rem 0 }
        :host([compact]) h2 { font-size:.9rem; margin-bottom:.3rem }
        :host([compact]) .section[data-kind=fans] { flex-basis:10rem }
        [data-kind=fans] faber-strip { --cell:5rem }
        :host([compact]) dt, :host([compact]) dd { font-size:.76rem }
    }
`;
