// Scratch buffers are written before they are read, so zeroing them on every block is wasted work.
[module: System.Runtime.CompilerServices.SkipLocalsInit]
