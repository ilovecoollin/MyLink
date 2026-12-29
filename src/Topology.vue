<template>
  <svg
    class="topology"
    viewBox="0 0 476 212"
    role="img"
    aria-label="家中筆電與辦公室電腦透過 MyLink 同步上線狀態"
  >
    <defs>
      <pattern id="dots" width="16" height="16" patternUnits="userSpaceOnUse">
        <circle cx="3" cy="3" r="1.1" fill="#c8d6f3" />
      </pattern>
      <linearGradient id="screen" x1=".08" x2=".95" y1="0" y2="1">
        <stop stop-color="#dceaff" />
        <stop offset="1" stop-color="#90b4fa" />
      </linearGradient>
      <linearGradient id="sea" x1="0" x2="1" y1="0" y2=".7">
        <stop stop-color="#c3fff3" />
        <stop offset="1" stop-color="#56c8c5" />
      </linearGradient>
    </defs>
    <rect width="476" height="212" fill="url(#dots)" />
    <g fill="none" stroke="#668bea" stroke-width="2.6" stroke-linecap="round" stroke-dasharray="3 7">
      <path d="M82 116V76 Q82 57 102 57H210" />
      <path d="M270 57H380Q401 57 401 77V109" />
    </g>
    <circle cx="238" cy="57" r="53" fill="#eaf1ff" />
    <circle cx="238" cy="57" r="40" fill="#fff" stroke="#b9cffc" stroke-width="1.6" />
    <image href="/mark.svg" x="211" y="30" width="54" height="54" />
    <g stroke="#28477b" stroke-width="3" stroke-linejoin="round">
      <rect x="28" y="97" width="121" height="80" rx="8" fill="#fff" />
      <rect x="36" y="105" width="105" height="64" rx="3" stroke="none" fill="url(#screen)" />
      <path d="M14 176H164Q162 186 151 186H27Q16 186 14 176Z" fill="#d7e6ff" />
      <path d="M354 183H423M381 165L378 182H399L396 165" fill="#c1d8f9" stroke-linecap="round" />
      <rect x="322" y="78" width="132" height="90" rx="9" fill="#fff" />
      <rect x="329" y="85" width="118" height="68" rx="4" stroke="none" fill="url(#sea)" />
    </g>
    <path fill="#628ae5" d="M36 165Q68 112 100 141T141 114V169H36Z" />
    <path fill="#3c65cf" d="M58 169Q85 155 108 158T141 135V169Z" />
    <path fill="#2badaa" d="M329 153V119Q357 144 388 121T447 98V153Z" />
    <path fill="#19868f" d="M369 153Q392 144 414 143T447 124V153Z" />
    <g fill="#0caf8b" stroke="#fff" stroke-width="4">
      <circle cx="143" cy="99" r="10" />
      <circle cx="450" cy="81" r="10" />
    </g>
    <g fill="#3869e2" stroke="#fff" stroke-width="2">
      <circle cx="142" cy="57" r="5" />
      <circle cx="348" cy="57" r="5" />
    </g>
  </svg>
</template>
