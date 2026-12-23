#!/usr/bin/env python3
"""Writes src/OneVideo.Av1/Av1/Kernels/Av1Butterflies.cs: the butterfly steps of AV1 specification 7.13.2 as straight-line code.

    python3 tools/gen-av1-butterflies.py

The steps are the ones InverseTransform runs one at a time, run here symbolically. The long transforms are cut into
parts, because past a certain size the JIT stops inlining the lane operators into a method.
"""
import os
import re

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'OneVideo', 'Av1')
TABLES = open(os.path.join(ROOT, 'Av1Tables.g.cs')).read()
start = TABLES.index('Cos128 =>')
COS = [int(x) for x in re.findall(r'-?\d+', TABLES[TABLES.index('[', start):TABLES.index('];', start)])]
PART = 90


def cos128(angle):
    a = angle & 255
    if a <= 64:
        return COS[a]
    if a <= 128:
        return -COS[128 - a]
    return -COS[a - 128] if a <= 192 else COS[256 - a]


def sin128(angle):
    return cos128(angle - 64)


def brev(bits, x):
    return sum(((x >> i) & 1) << (bits - 1 - i) for i in range(bits))


class Steps:
    """A list of operations on t: ('B', a, b, angle, flip) and ('H', a, b)."""

    def __init__(self):
        self.ops = []

    def B(self, a, b, angle, flip=0):
        self.ops.append(('B', a, b, angle, flip))

    def H(self, a, b, flip=0):
        if flip:
            a, b = b, a
        self.ops.append(('H', a, b))


def dct(g, n):
    if n == 6:
        for i in range(16):
            g.B(32 + i, 63 - i, 63 - 4 * brev(4, i))
    if n >= 5:
        for i in range(8):
            g.B(16 + i, 31 - i, 6 + (brev(3, 7 - i) << 3))
    if n == 6:
        for i in range(16):
            g.H(32 + i * 2, 33 + i * 2, i & 1)
    if n >= 4:
        for i in range(4):
            g.B(8 + i, 15 - i, 12 + (brev(2, 3 - i) << 4))
    if n >= 5:
        for i in range(8):
            g.H(16 + 2 * i, 17 + 2 * i, i & 1)
    if n == 6:
        for i in range(4):
            for j in range(2):
                g.B(62 - i * 4 - j, 33 + i * 4 + j, 60 - 16 * brev(2, i) + 64 * j, 1)
    if n >= 3:
        for i in range(2):
            g.B(4 + i, 7 - i, 56 - 32 * i)
    if n >= 4:
        for i in range(4):
            g.H(8 + 2 * i, 9 + 2 * i, i & 1)
    if n >= 5:
        for i in range(2):
            for j in range(2):
                g.B(30 - 4 * i - j, 17 + 4 * i + j, 24 + (j << 6) + ((1 - i) << 5), 1)
    if n == 6:
        for i in range(8):
            for j in range(2):
                g.H(32 + i * 4 + j, 35 + i * 4 - j, i & 1)
    for i in range(2):
        g.B(2 * i, 2 * i + 1, 32 + 16 * i, 1 - i)
    if n >= 3:
        for i in range(2):
            g.H(4 + 2 * i, 5 + 2 * i, i)
    if n >= 4:
        for i in range(2):
            g.B(14 - i, 9 + i, 48 + 64 * i, 1)
    if n >= 5:
        for i in range(4):
            for j in range(2):
                g.H(16 + 4 * i + j, 19 + 4 * i - j, i & 1)
    if n == 6:
        for i in range(2):
            for j in range(4):
                g.B(61 - i * 8 - j, 34 + i * 8 + j, 56 - i * 32 + (j >> 1) * 64, 1)
    for i in range(2):
        g.H(i, 3 - i)
    if n >= 3:
        g.B(6, 5, 32, 1)
    if n >= 4:
        for i in range(2):
            for j in range(2):
                g.H(8 + 4 * i + j, 11 + 4 * i - j, i)
    if n >= 5:
        for i in range(4):
            g.B(29 - i, 18 + i, 48 + (i >> 1) * 64, 1)
    if n == 6:
        for i in range(4):
            for j in range(4):
                g.H(32 + 8 * i + j, 39 + 8 * i - j, i & 1)
    if n >= 3:
        for i in range(4):
            g.H(i, 7 - i)
    if n >= 4:
        for i in range(2):
            g.B(13 - i, 10 + i, 32, 1)
    if n >= 5:
        for i in range(2):
            for j in range(4):
                g.H(16 + i * 8 + j, 23 + i * 8 - j, i)
    if n == 6:
        for i in range(8):
            g.B(59 - i, 36 + i, 48 if i < 4 else 112, 1)
    if n >= 4:
        for i in range(8):
            g.H(i, 15 - i)
    if n >= 5:
        for i in range(4):
            g.B(27 - i, 20 + i, 32, 1)
    if n == 6:
        for i in range(8):
            g.H(32 + i, 47 - i)
            g.H(48 + i, 63 - i, 1)
    if n >= 5:
        for i in range(16):
            g.H(i, 31 - i)
    if n == 6:
        for i in range(8):
            g.B(55 - i, 40 + i, 32, 1)
        for i in range(32):
            g.H(i, 63 - i)


def adst8(g):
    for i in range(4):
        g.B(2 * i, 2 * i + 1, 60 - 16 * i, 1)
    for i in range(4):
        g.H(i, 4 + i)
    for i in range(2):
        g.B(4 + 3 * i, 5 + i, 48 - 32 * i, 1)
    for i in range(2):
        for j in range(2):
            g.H(4 * j + i, 2 + 4 * j + i)
    for i in range(2):
        g.B(2 + 4 * i, 3 + 4 * i, 32, 1)


def adst16(g):
    for i in range(8):
        g.B(2 * i, 2 * i + 1, 62 - 8 * i, 1)
    for i in range(8):
        g.H(i, 8 + i)
    for i in range(2):
        g.B(8 + 2 * i, 9 + 2 * i, 56 - 32 * i, 1)
        g.B(13 + 2 * i, 12 + 2 * i, 8 + 32 * i, 1)
    for i in range(4):
        for j in range(2):
            g.H(8 * j + i, 4 + 8 * j + i)
    for i in range(2):
        for j in range(2):
            g.B(4 + 8 * j + 3 * i, 5 + 8 * j + i, 48 - 32 * i, 1)
    for i in range(2):
        for j in range(4):
            g.H(4 * j + i, 2 + 4 * j + i)
    for i in range(4):
        g.B(2 + 4 * i, 3 + 4 * i, 32, 1)


def adst_output_order(n):
    order = []
    for i in range(1 << n):
        a = (i >> 3) & 1
        b = ((i >> 2) & 1) ^ ((i >> 3) & 1)
        c = ((i >> 1) & 1) ^ ((i >> 2) & 1)
        d = (i & 1) ^ ((i >> 1) & 1)
        order.append((((d << 3) | (c << 2) | (b << 1) | a) >> (4 - n), i & 1))
    return order


def emit(name, length, ops, inputs, outputs, ranged):
    """inputs[i] is the element of t that position i starts with; outputs[i] is (position, negate) for t[i] at the end."""
    parts = [ops[i:i + PART] for i in range(0, len(ops), PART)]
    out = []
    args = 'Span<T> t, T low, T high' if ranged else 'Span<T> t'
    attributes = '    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]'
    for p, part in enumerate(parts):
        single = len(parts) == 1
        method = name if single else '%sPart%d' % (name, p + 1)
        part_args = 'Span<T> t, Span<T> u' if not single else 'Span<T> t'
        if ranged:
            part_args += ', T low, T high'
        out.append(attributes)
        out.append('    %s static void %s<T>(%s)' % ('public' if single else 'private', method, part_args))
        out.append('        where T : struct, IAv1TransformLanes<T>')
        out.append('    {')
        names = {}
        version = [0]

        def get(i):
            if i not in names:
                v = 'v%d' % i
                if p == 0:
                    out.append('        T %s = t[%d];' % (v, inputs[i]))
                else:
                    out.append('        T %s = u[%d];' % (v, i))
                names[i] = v
            return names[i]

        def put(i, expression):
            v = 'x%d' % version[0]
            version[0] += 1
            out.append('        T %s = %s;' % (v, expression))
            names[i] = v

        for op in part:
            if op[0] == 'B':
                _, a, b, angle, flip = op
                va, vb = get(a), get(b)
                c, s = cos128(angle), sin128(angle)
                x = 'T.Rotate(%s, %d, %s, %d)' % (va, c, vb, -s)
                y = 'T.Rotate(%s, %d, %s, %d)' % (va, s, vb, c)
                if flip:
                    x, y = y, x
                put(a, x)
                put(b, y)
            else:
                _, a, b = op
                va, vb = get(a), get(b)
                put(a, 'T.Clamp(%s + %s, low, high)' % (va, vb))
                put(b, 'T.Clamp(%s - %s, low, high)' % (va, vb))
        if p == len(parts) - 1:
            for i, (position, negate) in enumerate(outputs):
                value = get(position)
                out.append('        t[%d] = %s;' % (i, 'T.Create(0) - ' + value if negate else value))
        else:
            if p == 0:
                for i in range(length):
                    get(i)
            for i, v in sorted(names.items()):
                if not (p and v == 'v%d' % i):
                    out.append('        u[%d] = %s;' % (i, v))
        out.append('    }')
        out.append('')
    if len(parts) > 1:
        out.append(attributes)
        out.append('    public static void %s<T>(%s)' % (name, args))
        out.append('        where T : struct, IAv1TransformLanes<T>')
        out.append('    {')
        out.append('        Unsafe.SkipInit(out TransformBuffer<T> buffer);')
        out.append('        Span<T> u = buffer;')
        for p in range(len(parts)):
            out.append('        %sPart%d(t, u%s);' % (name, p + 1, ', low, high' if ranged else ''))
        out.append('    }')
        out.append('')
    return out


lines = ['using System.Runtime.CompilerServices;', '', 'namespace RecursiveAI.OneVideo.Av1.Kernels;', '',
         '// Generated by tools/gen-av1-butterflies.py.',
         '// The butterfly steps of AV1 specification 7.13.2 written out, one method for each transform and length, over lanes that',
         '// each hold one row or column.',
         'internal static class Av1Butterflies', '{']
for n in range(2, 7):
    steps = Steps()
    dct(steps, n)
    length = 1 << n
    lines += emit('Dct%d' % length, length, steps.ops, [brev(n, i) for i in range(length)], [(i, 0) for i in range(length)], True)
for n, body in ((3, adst8), (4, adst16)):
    steps = Steps()
    body(steps)
    length = 1 << n
    inputs = [i - 1 if i & 1 else length - i - 1 for i in range(length)]
    lines += emit('Adst%d' % length, length, steps.ops, inputs, adst_output_order(n), True)
lines += ['    [InlineArray(64)]', '    private struct TransformBuffer<T>', '    {', '        private T _first;', '    }', '}']
with open(os.path.join(ROOT, 'Kernels', 'Av1Butterflies.cs'), 'w') as f:
    f.write('\n'.join(lines) + '\n')
