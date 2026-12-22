namespace RecursiveAI.OneVideo.Tests.Vp8;

/// <summary>
/// Short streams encoded with ffmpeg's libvpx encoder from its test sources, with the frame checksums ffmpeg's libvpx
/// decoder gives for them: <c>-c:v libvpx -f framemd5</c>.
/// </summary>
internal static class Vp8Streams
{
    /// <summary>A 65x49 WebM with alpha, 8 frames, key frames every 5. Checksums cover Y, U, V and alpha.</summary>
    public static byte[] Alpha => Convert.FromBase64String(
        "GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAABhVEU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHWTbuM" +
        "U6uEElTDZ1OsggEnTbuMU6uEHFO7a1Osghgs7AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmsCrXsYMPQkBNgIxMYXZmNjIuMy4xMDBXQYxMYXZmNjIuMy4xMDBE" +
        "iYhAiQAAAAAAABZUrmvMrgEAAAAAAABD14EBc8WIsGA8Lb82sC+cgQAitZyDdW5kiIEAhoVWX1ZQOIOBASPjg4QF9eEA4JSwgUG6gTGagQJTwIEB" +
        "VbCEVbmBARJUw2f7c3OfY8CAZ8iZRaOHRU5DT0RFUkSHjExhdmY2Mi4zLjEwMHNz1mPAi2PFiLBgPC2/NrAvZ8ihRaOHRU5DT0RFUkSHlExhdmM2" +
        "Mi4xMS4xMDAgbGlidnB4Z8ihRaOIRFVSQVRJT05Eh5MwMDowMDowMC44MDAwMDAwMDAAH0O2dVZ/54EAoEg2oUZHgQAAAFAlAJ0BKkEAMQAARwiF" +
        "hYiFhIgCAgLEewjmfhX4gfs5/jPkYpD8a+8v7Af1DLCeCP6H+O/9V97v8l/IDsAf7x/Jv7n+MHaB8wP8U/i38w/qvup/wH+e+YD7gP8m/kfqefxT" +
        "2AfQB/kX9I9B3+5f4b4Af1T/vnuA/yb+UfeZ+//KA9gp/Afwr1pXsN6l7gL+A/hn4Ivkn4hfjN8E/zP8AfxV4wP8U/If8wMtm/KvgAfwB9wH+lfl" +
        "H6qv9V5Ab+A/1P+Kfsx7PX6r/R/2A/qvuJ+Af7v+WH0C/yH+M/0P+k/s3/Sv/7/0vsr6lH9Md4ywrY8YUCAfngW3lqj/DrnY50i8tU9rmtUnMkMR" +
        "fO/KR/o27bJ6OR2YV+UT1ei4MoMmyJYOZ+0h85GhrI78NagfjdqNrmLA/vLQFT2LkSXMAnkJ6ii5a7XQWmonVtJWCIQJXJoO2BrZG7fvo2hycSAR" +
        "IgnAigu/9OS0lF07f2we/FacmAdkbnocINGdyc8L2IR6rtDgnesedmEd8mz7ZLl5TnGdcHNdJ7nfCPZECFWUeLV+dWZp57Uj5qBpQmeaOvFAbg+A" +
        "Oqvkh4R//TAAGpMWhuYnv5JRhELElFXWriF5JTmZz8qD/P5RnfIoaVP79SkrO9MGaCtkf/so3spnb2POftfOpqQAuCibMIJmNsQA38ZvmwSKCZR4" +
        "rkerKfI6sqhNtx5al9rHFjaSmWL494wL6j+7Lf6YtOLS8w8SG9OvR4QSka5921r//NZp9TEPkukfQH5rQaIr0Rv1b1+I6PvT5thiDNJULhj6gF2j" +
        "AHc9v0nFHGi1cPUkKdPwQWm9iyslk12fZjVe+lHv/e/gSwCmJcSTsuJQfTMU5QX2M5BVC+9h8kj1L19vFOHR6NSXwfXfAGgmBHppAgh//M+XvzNv" +
        "dd2u3jp12+1GSrhNfyCvBuFswvVlFlMF8xyRjX+kTVV5vxKnOFQaSCLWnkbOpMwtIAk6XqydNUCk6sa/VBVuZowR9fOiK+gVY/7H6nbZ4CoV//F4" +
        "esvP7Eo8h44stjMuJj6FlpsCai1je8KWEeM5KVsXYD1l7gfqQMOBHU8kaInUEZJxG/fwqco5XKOfrNgkfrnO6IaGFbDQlahm77wS3//5FPl8BMdb" +
        "hBu5CC71iMnkJeKJ+Szov/srDpGhWW8fDeOryj6wO9VOaDZ3STink//jzwDhT36BnKqxJjO04DVrRdO1vEUZW3sfb/+8cjr50pFhWaMZ2JLFcKjl" +
        "5cfZ3oEpGVKCeyFgO6tiVDKoMpBQ3IQLU/bV4B//52xrDSr4IpVS6nyJ8/zbK5gRdR2lvQY608Vtv1wBZNFoiR67H63LUsSSUePYmLFe3MBVLUfy" +
        "Q6wKA7HIAwkTUf+vIyXr/fmA67ND0D//N1Bz8DYxPc1Ja4tUYwSIr7a6Nnqkp4KDJ2+2URSC7qEYnpOFTSxLrTUuQaPHGvL/+WIhsDCm83gCQxUg" +
        "u/Dupj9lge+SUEpTxNFbyJLSCnFPpftoyRsjRjh0hh7IbaJobQw/nEj+6x99pVnP/BEGL9pjNG8uu9fvOP/mPzVfIFdp4n0TJrBEy4V7/zCGEyAy" +
        "nfWifGlmlp/jTfyoM2mZmm3Oyd+uNRqbIK2WBD4FKdxG0nQAGP98XUIIgt3r4pkEUUFEbO6vimQRQ56cZ5IMIRq5NRz04zyQYQjVyah3dCUjCJBI" +
        "CAnoJBICSyGAWm4ElkMAtNwP+8bwo8QbMQd70RP2zJySGg3aNoV2zJySDRjf4RvsOBoxv8I32HB/+C5//5zICv4Ay0A13hDXeEwAhVkSkXACaxsm" +
        "yXlRAZyGsiaKUQRiH/O8R9Dcogg0p+Gz77Bk9o5yITpgEQjBAR5lkOB2cP5laFnMe01lczXLJqM0eZrFVrztXM2R23OiqFVJSzPKjhWH+LycvHnU" +
        "ux0OznsqF5uHJcVwYvqvGk4QuqcFn0MhVKbAGbyWOrWFL/1RnHFNMYJHqzDy5CB1ThfOGATxnGWkzNV4/amCxvvvkG5ziZzcnTG9lT+duLiW/4WO" +
        "vchFEEsW9fjFZ5PUrZhTqLYZDMYfQtOMlfsl5g8bdQShXTG4gClRmkHkwmAMBIRESPsYTKgQVo+NIghIBzwAAAHc8eACOSGQAAIEAgB1oUHopkHl" +
        "7oEBpUHfsA8AnQEqQQAxAAFHCIWFiIWEiAIC7iQM3q3r/W/wa/cfmXf0l5FiAP8B0APYA70ue1/gDrgf8B5qH45+QHUA/wj+A/0X8lv5LyAP6A+1" +
        "/cykKgMl+zH0THy1jfUDXqlyFBCLzM3NGOFyhdRDwJ63x+HVAT8mtpg2IeeJx/AKgR9wX2+ovdoA/v//LVI9404VI1VusJF46nchb/VaIquc+DZM" +
        "0axdiLoNSlOdOPKrmhERcs+OpUXnMCZ1/2rX8zL/5nqpuaNbRFnAciUQj/+fTX8fOCC8eIQry1mmz4zlisNOVCeNg6tRAQPRXl+7sacjxkrKO1JL" +
        "Bg5Cq9iKAqQiTKRHk3DLBIl0zi/OL7HTlwMLgagAAAHBOLQygAHyL7DWppQTU1qQnh86uIzRjy2XvuQYonWLFKpJwpsp9pey6zoQMGkJ4fOriM0Z" +
        "C6Wh7c99CuRkIQowzchll0AIk2ZuiAhSHN1z6MjQ6TIad1V182usF4+4OHAAQdrp/Yj3XUQPZkCd0f/9YJ/rTcUoccLP2zIhE62agppQTU1qQnh8" +
        "6uIzRjDTuZBks6pGXmnjIGCMhmI585U+J/Bei1OfYj9MbXd7QzEQwAAAAdLBmTHgAD7chyEk8E/ALv5eAEsoAACgQRihQJiBAGQA8QIABRAQAB6Y" +
        "hFoVbLr/DTAP/AAIBQcljQDhQr25OiXOyG+Mb+OHzFDdasctpIEv/+92jWj6z0UypnW/pHL18LjUNG7//0D76W7Jfi/92iip2rOc7kHsO5BjvQAc" +
        "se4DswproQtcOLlVMAn1GkgAUFPgBQAAENxSK1wgAGByUmzwAqUQHyCFAkjCAADT3DuieAAAAHWh96b17oEBpfBxBQABEBAAHpgyHXjugvRn+/4A" +
        "5tpkw4Pu7U5qDE10ufOcn8CYGx5SJHYUOPAA/vDeqxAL4kYdQz2/mSB4tTgj7ct3lCdmTWdOuhajRFmt4MpjneF49QiArCnDhARPE9dZGDgeh+IA" +
        "1qiE8QuB/SAA+4GcoED+oUCggQDIAFECAAUQEAAYDJTM3LFMlyUPyFmAluQ4TdDiwom+zn2oA12zuVvyR8xIulQrL4BbAf/9n//FXM2CLMmc+1Fl" +
        "8m7Oc/ukz8EczWZrjtrLO9xMrqiutDZaYtxhVpcTfhHQf/8cvennWtdXv5YxY8PpM40B9TFBTEFONzhUkqy04E7N+guD3CvaqVQAGAekiHYBGBzx" +
        "CsEoJADmU+uoAHWh1abT7oEBpc4xBAABEBAAGG+dY4AN3KOe+J3smOOfVnjW2E0QW6pBvXa8AAD+8N4kk27ozAJa7bjFkEJzfYbmDRXYMmqZg+od" +
        "FtoP+fkGVUj/6C0njAD7gZygQNGh94EBLABxAgAFEBAAGAUwo9VENgauVAElqWKczNg+ElbEjgCMCn0P6P//j1l/lsmWm2OISvmPLg5B5ibH+PF7" +
        "TOX4D9fi1TnBWiYFgUl/3zH/dsuLtD46CYA0GOSCp/yAmSx01Z+7JZ9O+gG0IMoB8tKcaBKmNAAAdaHSptDugQGly3EEAAkQEAAYACkKbUfoNdXa" +
        "IOaqFEqh3+0TLC4pLebOMtOm78AA/vDeJI959IbxPJhmmKuDZTkKlmv/SB+H3co+oA4qX97J660AAPuBnKBAx6HugQGQAFECAAUQEAAYB2/wP8Bl" +
        "5oASVnVh4MhT4831xUGWf0Z/VgQUd876dsutQCNXVagEmvzT2cYiEV0/a3X/+MIMi2ujQ1d7HxaLU8Un8yy5kzx1YidCqUuW92413xMYvGvjw2gX" +
        "gplV4NHMcAB1odGmz+6BAaXKMQMACRAQABgAK2E39AAidYGlNa/vbzYmKYCgAP7w3iSPTN+quBwQn9Nq/ljBoa8v97J7PHUGnDjmrBQMuY9P72Tz" +
        "rMFSo+K0IAD7gZygSEOhRjiBAfQAcCQAnQEqQQAxAABHCIWFiIWEiAICAsR7CN9+P/hf+1f+A+RijPx77xfsB/cMsJ4I/of4+/0b3u/yX8gOwB/w" +
        "n8Z/sv408AH+K/xf+Q+zl/Af5n1gP8j/jHqY/w/rAf4//KfQZ/uX+G+AH9Rv8J7gP8j/k33nfv/ygPYJfxT8K+2bz3nY/1R4hOwH8M/BK8W/ED8b" +
        "vg/+OfgD+KvGB/in5AfmJlr35V8AD+APuA/0L8nPVA/lfIDfwH+p/xT9mPZu/WP6H+wH9V9tHwD/b/ym+gX+Rfxj+if0X9mf6d//f+t9lfUo/pjv" +
        "GWFbHjCgNBRbeWqP8h5vficJRXUZ7IQlZg2S3tDtiP/Rt22T0eAfjJyier0XBlBk2RLBzP2kPnI0NZHfhrUD8btRtcxYAP7A91j1b764AwE6k4eg" +
        "tNRQCAoCAbe1gBboT4NfPqWmMQD2FSKW7204X1o/+U15KKdqSjGgHKI8yMXILyb3PjNH3xnHar0h2JgPeW6l1aTf9ptODeBIrHs0B0ZnGEfHcn2y" +
        "ukBXDnDRBJRNhipwXVektDNKpn8CXr5aQtgah//boL+rDe2adpZpHNUuZHaH+1AOdfhbB8bh3iMKR6Mcl91TjrzvP3icil//fxQQOIuZiv871UhB" +
        "tXcHJyFmBU0Ad4ct9Ehs/BOtzh8l61S9SDVf1WfnXDdYU8C21nDqBWjD5KPxOtepNurN4UEp9sSF7ltGJCAQAV/ZcLX/+azTenEADuN2fGK5wloZ" +
        "xi9EH9vTrvkMfpCwQtSisbCNblAIAVGpNYW2VogLeUotX7lFVx3P0GvJvxmIQGW245c/9b8mNoqcthwdT5uwI5ioVidkAOZQujywDyOBH+EdWwr1" +
        "bZw4UtlqKuRzlZVpCoz/nEH3//M2lRwjPSj1Wmby6Tad/9ndVJ03G2XGvRrdKq0tRxH/6RH1J5biP+RQXpCIswNc4aAfkBET0vD0XmvL0NY0Z9UE" +
        "rxmhCIaGn74iB8lQCUDjAchq5j/8Xh6zTAkT1sajmU2ROE17FqJSoKtc+fcU7ZtOclK2a9Cl7Wju33gmWt5gbPIInSSYwLyPQaIghvDbL2uoDCTE" +
        "vB6nu/EnX3x4wT/BPmP/+RUDW0CigNg0PIcG9XyUHFF015EnarvgWNxQ2ceml0gf675NiVLzbIvI4Nch6zP/8ef6sK7IeOJXO12ESwRkTxxRww4l" +
        "wabb9uv/vG7VfkRsahgVKqz1ndpgjFRwwQR6bR/CCpCzuKKUUAgvcuDcwe0AMC2VSyF//52s0hYBM8TXH29fzsFXzV/zToZdEuHrbo/aX07IkySM" +
        "11mOxbOx+ty1LSh1+MfjgnhmlcrFHA8JGyzsS6VKvAD0//jFATAIETpR/fIpEf/zdQcsslEjRUIBQ7hVu8U1duiY0WGsFCLGQA6fVzwdBBL19fHj" +
        "RiXUQtC7mu2WZ5nSlsup54h8X0o10iFCACykyyBFSmMJ+kFzxj1/gTtVRxPAu+9K9bAyGk1mN/jHRtWbgq/vbxmUfu+KfR7//BDeCfs5nMiqocJ7" +
        "LH/5j6u+K35QVLnYYL1Dkby13ym2PEr1yT2d8aSxp+/nP+NBMCDnfw9eXcz5ajqDZuhQM5YEOHK9kcDX0AAW0JdqgyV3YmYsw9D+XcFTMWYeTt3r" +
        "EkA0ZuSuYTt3rEkA0ZuSuYOBUGDo/0BAD9eqCBAEpwCMybISnAIzJsh+/iwlfoQeBJVOVzBlsekpbPrlX86Gx6SlmdyN4RsUaBncjeEbFGg//Bc/" +
        "/85kBUmAYl4ZVchlVyYC4x5YVAhqu4KrljW8wMpTJE3IvexS49tqe8sGhYCU/3WZ34r05rh7Jgv/14fEUeiZMvkuLFS6FvBa+8R+pUT0J/SccnQK" +
        "xkSdCnG3XSyLpAJs1gwso1Wu70ksv2CypODTyW2S7eDjcphfzUU5+hwY6ZulSMAFqqx3t2gup2FP36ozjimmEIoDWSyLaBaLw3EzzJ4zOGI0DBBN" +
        "xHWQj8/C61QEdJOmN8uWay+vi40mFiNGOOqAaMK6Nv+V+UNz+wqqm/MU9eA0eDuXqHF6AeUVwSkPs3GgCoSWuhg8AYcQenUC05l0ggoj4pKCE40A" +
        "AFRQDgBlxbAAAGNrAHWhQgSmQgHugQGlQfvQDwCdASpBADEAAUcIhYWIhYSIAgKcFfgoLXb32fQ/w88y+KB+tfJtQB/gOgB7AHerD2v8Adcr/dPM" +
        "F/AfyM6gH+F/wP+g/kr/IeQB/QHw7DnFqA1TPcLD/IoRZLzRqOslEt3wfaXRsMKqpykwZCAFRyNexdH/ekFRJUpD9NO6hQafZLQpfa6A/v7Wmguf" +
        "1bcT01wCmHaFOyjAR8SkdnJJ+6kYymXOuJsAM2qZJfTFau/7VsMBp/8z0nAQe0lBIv/lUTH7Dx2DlIh1ogVYYtsCXYPRpi469kFu/pRx3z+peAxt" +
        "9WOBe/KjqTblsgqSsCya/KtP5ah+lbePUE/3jN9rCzLZMI1EkJUoIAbxFazWIIdV7Zo8K0kfHXXc5bVnVQxnOPVf/icP61DKY6+clsbSijwUn48s" +
        "nvFpsH/+bX/1p3ql3/+PA//+QfBAOlIO1zV3UY4Rb1Ux7jyAbjJ1QDvL/8JgLFfvPcn2j+1PLpCl3rElz1CtnYBQPGXoD1VXui13XyGguhVVktIN" +
        "ksXPgz50Z0snstQEF9bIYyeOG+qnm2jztj2pdHQeFvvmgp4sy47QPZHcFbAAc2Q2oLpgcGS3j6ktgmJcxc/bIKkrA17NMN6eOOq3majewNH0g0Qs" +
        "Jrtv+WEuVWt3D8kH6PNcANS8cGzczNQDOAAF/ACgQTqhQKyBAlgAUQMABRAQAB6lpYAtTMgKf95VimfsnNhoNyN8jyASvb9pR+WfNDy0z/KV7bWf" +
        "U+5DXMvNX0f8LxrUE2WVU/4u1X8vuzWIKuuXZlM7XGcBNlLu+0UNxLcDkcax7U8JFn3Hvo8zmaFo5WLTwCHUlCkA2ryYUh1KnZh3ZCoDIzv/4hlW" +
        "ZpCdAP83//eEI8uboqQYsaAAD+rATin9fCZQ9AptoNDoN8bDS4AAdaFAhKZAge6BAaX8sQUACRAQAB6diqqRA/Jn+/4A7POTw4L4w+8ixX5e+sHU" +
        "ad6iO/H5inRASUbUMJgA/vDeNjmWkma0ztin3fyEyBjlDy3fVhcGWD+sAVatnS/3+tYh1J5EPjv2L7Qnfwl+IoC3LIvP8bwZw/iDTfwiMiark613" +
        "n95ZLFEAAPuBnKBBA6FApoECvAAxAwAFEBAAGANEBmKv1/xVQGtCx6m206hC5CZgxY7tgZRJNimGEoJTsUFiVb/w+T7m4LUlMbbqiYQfULgUS7YM" +
        "I3L8rDHifFit6bGsahb2tozQXsaUpaf5K9bpL5ec+4x6NYeY230djMZ+E//9HkOXwy+ITN3uc+6IydID0+xSNk7XKMSBtU6O9GBLuN+Ne45xK6r5" +
        "ixKSXzCjoJADBBHwMAB1odSm0u6BAaXNUQQACRAQABqry2IABOWBTrgEn8GGoFvrAtXm6kPiDlzZX7DgAP7w3gIgWVaA1gmOXmf0oPwEBzYcodeR" +
        "FJmfaeyYA0xzqJaKtL6/gAD7gZwcU7trpLuPs4EAt4r3gQHxggGn8IEDu5GzggH0t4v3gQHxggGn8IIL9g==");

    public static string[] AlphaChecksums =>
    [
        "34791821340f81b93c6400038674d4cd",
        "be338f5897094ecef2373827f9f415de",
        "655a324ac42bbc8055aea8cf751f2ae3",
        "b96ed003b4410bae626fc278df3cb057",
        "4ab562a246eb6e630573609a8e6026bb",
        "b2d74184381f9d1e5fd2b0e44629fe56",
        "09c2c87a5c094a2e027b1f29e130af84",
        "84fa0c482a9a5bba60fb913fbf030e23",
    ];

    /// <summary>65x49, 6 frames, one key frame.</summary>
    public static byte[] Small => Convert.FromBase64String(
        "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");

    public static string[] SmallChecksums =>
    [
        "0f3342463ce175aec42bf6cf29b62139",
        "1ca925b0ef204b6408628888c2304908",
        "45058695f1433b924fd5a9c7f046ab5c",
        "a1ab4667e26c6ac7da994da4c5f17d98",
        "ec50773d97b6db20e06185d57ad8c738",
        "adeff6adf0991fb0ab5f89cc36883b01",
    ];

    /// <summary>33x97, 5 frames, one key frame.</summary>
    public static byte[] Tall => Convert.FromBase64String(
        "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" +
        "JIvG+MC2gAAA");

    public static string[] TallChecksums =>
    [
        "b0527827085c5e096bc4ece5e1072b8f",
        "4682c131abb3498f92e6990ebc3b8781",
        "b954d3ff5c2c4b4d51ead270dfabd7fa",
        "c226bebc9fec489d6a445916691175d2",
        "05204b16ef62504b5bee33f0a1ac3cd6",
    ];
}
