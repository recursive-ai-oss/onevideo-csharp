namespace RecursiveAI.OneVideo.Tests.Av1;

// Short streams encoded with libaom from generated pictures, without CDEF and loop restoration, and the
// MD5 of each frame as another decoder outputs it.
internal static class Av1Streams
{
    public static byte[] Inter => Convert.FromBase64String(
        "REtJRgAAIABBVjAxYABQAB4AAAABAAAACgAAAAAAAABxAQAAAAAAAAAAAAASAAoKAAAAAzX55tfAAjLgAhAAl4DEVjmRQN431Q24aXmvVhCNGOL6" +
        "4QRj3ksMlf+eqXHEXJWxc6FHbMq/K+6I4+uQu2OSnXXy8Hyw2rGgIf3JbM0pOa/4/dJfFsY7vNNMjRBSX77G0o+yT2c2GaiI+pxnOuCu/T+Ar7DA" +
        "oFAX6S+IqiC9B58m/C/mhr/99zs41QxlLVbQCGlnGwqJm5V4bhw2T3ZD0WjCTaqg9JnNggj7k0k0wXjgfuBlQaMTV3WKp+Mp+KoVZLXTJgGWE5nS" +
        "97dveZuw3hw2J7XZD/ez8ClhW8eq0iPRCFQeAbLsxTaxaI0r0lmvOghGqRTLmKnsM6VBP4jC+G+iBLZOXEBosd3I9+o3dPK+D8oAgsdeleIU+UGK" +
        "OL6w+cf1yWAYLQ3THj3Xo6YvqcXbemsS5ap6E9HQ4rLF/zutyZb6GuPtCcF4KyXnu2Jevcn1m/kYaDC/9w9GwBgiW3UZnIp2QK5NoBDsAQAAAQAA" +
        "AAAAAAASADLgAigE4EAAAANLMGNzvaCoANq55t8NCsb+WJP0s862M3DU2XODy8Ika8fFL3RMUFT1opbjHcf4avyQzS6yIpEz2AOssOe50o/ExpT3" +
        "1jHBBDWAYi2vwfcLSHLb1Su/9vVlFhUEuherp2B86rY+krvyB7Nbe2umk8ZtH+7IQm1jvPgyWxsbWwNaDBZkQyoYPE1erbNGhyQtEwVG5gGbgjHJ" +
        "1Y23xq+dPe6QaGEmacFnoPt5CZ5bifDY9s7lFlfBr4PK/LqunOHhNyAHE2+6uE30TVe4nhvbqrGA96VBwv9TSKyMo6rY8mubp4jikOtPQp51EOhq" +
        "1M3F14AylzeLR6Fhtujl9u05jh8hUrWTzoqXhZXR4boUtrFOa9qXhPicBn77zNOkSvxSbV0xFhLaJOogymjYPMyAp0rW5Dv7Vi6npYwG1O8/8KIG" +
        "Im1NLyKRvRxrDKaDq9HG+c344i1WE1eeFMAyWigC4IAAAINM0GKzlyC1/iH/uXfgv81A/af+MD+Uv02A4MJ0Aq5Zer/d40n9GjvkJZEKnrvPy4aZ" +
        "nMGG5vRK09EBaFNetTNMDk40edQ8kHlIwpinTTjDattOijIpMAPCAACBBpuAFPHpicH4X/gy/Kvm4NC9O08pAJiOK4FDjUnEmisfqdYFAAAAAgAA" +
        "AAAAAAASABoBqCoAAAADAAAAAAAAABIAMiYwBkQJgAEGm2AAEIeJX+Wf+F18N+tA/hH/DF+RfTyXoEfTnE7aPAUAAAAEAAAAAAAAABIAGgGYlAEA" +
        "AAUAAAAAAAAAEgAy7wEgCWQImQADTLBktzN4qADeIg5bH9gU9kV80r5htvqb3xTrF21ybTdr3jFTTBBEaLOus3LFn7vu/3v+cgkC+zhuRx06qfy/" +
        "wwG6y3Oicg0lj+r042TRuHNT0muQfKV6RMQck3sasRO5HGiEp2aHxewSaRzhp+I5VgHW7oafp7gHho9htv7WVDm9PdMtENVW/w+d9nC8/T2V3Prz" +
        "eZzqCqZc3NLBTuq7/eHXkOvyycfmd3bTIMQJJh81DtySTn7rd+QblNv+1mhzaMrcqxQirFnsQsWl90dfbUmWGOnm9rK6WqmKbsb4EarcZts+LomC" +
        "gDJ7KAYoCJkCg0wgHNGXhaH99/8Ar8P/oI/33/wj/Q/UwNFGT+L3oYdvTD6t/WkXYozx9yT8cFXq2WUuhapzbQ6wistDW0a8uENbRVxep50iaKQQ" +
        "Tt4vRpo0/utuRCn0iTeM6zkdTkHW5xRSCFD/nR2+O3WLST03jZxdq5/WMiEwCiARM4UGm2AQayuJw/3b/v49H9IA2DD2wm80/8Y56vwFAAAABgAA" +
        "AAAAAAASABoB6DsAAAAHAAAAAAAAABIAMjcwDkIbwhUGmmAhCUwJwHj/78f44/N452DPca6e3agly2FTCpeCC+pQT5CWN3gXSh8GCM8oHBCQKwAA" +
        "AAgAAAAAAAAAEgAyJzAQAQ9yJQabgBi5BYnfwH/i7fL/rwDKVR+3YR0yPfEiYZ9cry1SgBkAAAAJAAAAAAAAABIAMhUwEgAJ4j0Gm4AAAIvtfMcI" +
        "AI0jApg=");

    public static string[] InterChecksums => [
        "39b2fa03cdcf60d3acb175529ea46f0d",
        "cc166650e7d58b8bda793937d33fcf08",
        "1647d8f354538dd0b7cfad26b0e1db0b",
        "41f720bf39cf5d62456de416949db0ab",
        "cbc7feba82b3493478a60cf780b5dbd2",
        "489e6179eafbbfb7199818cbb4772101",
        "925a350147e927acab7889bd376bb8db",
        "d27c02fac7bc4bd1adb51bd66cda205c",
        "59d3b65f05b9240c72c4efcb2f7f626b",
        "133d84202b1f117916724d7cfb1ac631",
    ];

    public static byte[] Screen => Convert.FromBase64String(
        "REtJRgAAIABBVjAxYABAAAUAAAABAAAAAwAAAAAAAADcAQAAAAAAAAAAAAASAAoKAAAAAy3/za+ABDLLAxQAJcAGAEIFANh2SxqSezotWMc4ZOXw" +
        "NOm1Tvz6DxnH8n+x+9udlL9G1qP/6XsAHOxNZHk8DxAQ8iv9C3pgCBUou4J7MKB72TOwoh4RR1tCr7oDi1uGY5desGlIcC94GLXDSHOLG5VI1VV0" +
        "74i4FArz8vG+batZWDUujSMjFMeHJsq5+LRSjA+6Ts7PlQT0V4HhtVfuAqUx5at2EkVpggjjKhHRllxRbWqWc927f8U87OB/xIHeT2OknTEAAAa9" +
        "dmnrrcwuW4nvYFazZXaSlNj49VHc7lr4D5dSwROdSpCwsc0qNG3Rti665ywVJSQEl/Zet/ZGb0qs4zokwLnmDcpsbYLj3mLTb5caonMkOrLU5+lG" +
        "Q0h1JWK/q15RxvW6BA7HPEKTz6Kj8TkL5o1naaMdkAcZdi/vLpXHhAkzc4POBeexsKwVgWc3+XRoLZWNz7nBRLUon+cGLwJHdidbt2elO4Qtkxyj" +
        "vrODYALS7myoSuUrGu7E/CIus1bmp+y2z1KVnmXKfWIvLO3oMAFc3Egazn4fc4JOP///KHWDhQ/kt7QJqEx7n/zbFt7Wn1heqG9PO3GNOPyzZZmu" +
        "6o4bz5M+VYmyBxPLAUfw6zoAAAABAAAAAAAAABIAMjYyAeBAAAAjTeAsAAcIgADQCuWgUHDmt4EqThQ2270CSLUXAhBESCscvFK5uQhQ/v4jly9h" +
        "9GBBAAAAAgAAAAAAAAASADI9MgLgggAAA1AALAAFiIAA0L9rnMYV9tPoCLSCxTbSpF1g9sXoSX5Q4IViaw0pPBVyEehEHcr4q+dtgQUf0A==");

    public static string[] ScreenChecksums => [
        "44670ebdab7c9be12427e6701b609715",
        "59f234c167b97ca4c8a4787cf4db4c9d",
        "24ae08d473e124fb32dcf457c08c83b1",
    ];

    public static byte[] TenBit => Convert.FromBase64String(
        "REtJRgAAIABBVjAxQAAwAB4AAAABAAAABAAAAAAAAABpAQAAAAAAAAAAAAASAAoKAAAAAq/3m18ICDLYAhAA0ICDDRYo3Wwmirii/qUOJpxQspSm" +
        "ssojoOyd2oHwAuetQHHfXg75TaNnwwb3nlG+9GRIhMaIHaUYq2uuoFU2PBN2A+XOP7Fk/ClfMlqScJ4JuNPfh8sHBl9Md5KupDPaGf7n+NT6ffdd" +
        "AGtWw6M+BwPWG6PtB0z4eYBMMPOO/Jrh5cAWP21pEAiAGk4NBnmpfAIOuq1ULcyog09cryRAd3zJYxavoRpnuLlrF2zy3P0nwDUqxPCLxDAVBh5V" +
        "XA4/1ZLWh+HayT+EzVdrYDBEbC+r5GErGcSeNVfMFc3G+8nnVIwvR2hkrKcjS2NJe9jyBJW1Tp50AUU+Tz69qQdOOa2HBMixS6Zj04m75P0j6Hqt" +
        "9Z2JN+0yEjs6FK/O9dyanxlT0KW+jmQVHe5wZ/mUJfC9jd4eEpxNTDifE3wHAd/aoF9UzJ/VsWDXKBW01aZtKlIbaFqeJwAAAAEAAAAAAAAAEgAy" +
        "IzADwIAAAAbcADlKGiIA0A7NFWQ0RsKgWkxXoGADmCJF98f4OQAAAAIAAAAAAAAAEgAyNTAFwQQAAAbdgDgNmC0A0AFLEx9gui4AyM5jqxd9zfm1" +
        "se4FSJYfqlCJ12GfJKR8wS/nRV0gLQAAAAMAAAAAAAAAEgAyKTAGAgQEAAbkAFiknCUA4rN1dFOz+4k6zbtUgoNMLHhZCsfS/SRXKtKU");

    public static string[] TenBitChecksums => [
        "abba99a3c9c5894879b284ac68cec59f",
        "c67297af3e68d0be8b223e098e74df3c",
        "51beb360c89ab0fa20628a836372c987",
        "82fee7135a55d3e1ec5c91e78d3551d8",
    ];
}
