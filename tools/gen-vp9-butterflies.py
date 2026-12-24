#!/usr/bin/env python3
"""Writes src/OneVideo/Vp9/Vp9Butterflies.cs: the inverse transforms of VP9 specification 8.7.1 as straight-line code.

    python3 tools/gen-vp9-butterflies.py

The steps below are the specification's, run symbolically. The long transforms are cut into parts, because past a certain
size the JIT stops inlining the lane operators into a method.
"""
import os
import re

D = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'OneVideo', 'Vp9', '')
s=open(D+'Vp9Tables.cs').read()
a=s.index('Cos64 =>'); b=s.index('];',a)
LUT=[int(x) for x in re.findall(r'-?\d+',s[s.index('[',a):b])]
def cos64(angle):
    a=angle&127
    if a<=32: return LUT[a]
    if a<=64: return -LUT[64-a]
    if a<=96: return -LUT[a-64]
    return LUT[128-a]
def sin64(a): return cos64(a-32)
def brev(n,x): return sum(((x>>i)&1)<<(n-1-i) for i in range(n))

class G:
    def __init__(s,n):
        s.n=n; s.lines=[]; s.k=0; s.t=['v%d'%i for i in range(n)]; s.s=[None]*32
    def new(s,expr):
        name='x%d'%s.k; s.k+=1; s.lines.append('        T %s = %s;'%(name,expr)); return name
    def mul(s,v,c): return '(%s * T.Create(%d))'%(v,c)
    def rot(s,a,b,angle):
        x='%s - %s'%(s.mul(s.t[a],cos64(angle)), s.mul(s.t[b],sin64(angle)))
        y='%s + %s'%(s.mul(s.t[a],sin64(angle)), s.mul(s.t[b],cos64(angle)))
        return x,y
    def B(s,a,b,angle,flip=False):
        x,y=s.rot(a,b,angle)
        if flip: x,y=y,x
        nx=s.new('T.Round14(%s)'%x); ny=s.new('T.Round14(%s)'%y); s.t[a]=nx; s.t[b]=ny
    def H(s,a,b,flip=0):
        if flip: a,b=b,a
        va,vb=s.t[a],s.t[b]
        s.t[a]=s.new('%s + %s'%(va,vb)); s.t[b]=s.new('%s - %s'%(va,vb))
    def Sb(s,a,b,angle):
        x,y=s.rot(a,b,angle)
        s.s[a]=s.new(y); s.s[b]=s.new(x)
    def Sh(s,a,b):
        sa,sb=s.s[a],s.s[b]
        s.t[a]=s.new('T.Round14(%s + %s)'%(sa,sb)); s.t[b]=s.new('T.Round14(%s - %s)'%(sa,sb))
    def neg(s,i): s.t[i]=s.new('T.Create(0) - %s'%s.t[i])

def dct_stages(g,n):
    n0=1<<n; n1=1<<(n-1); n2=1<<(n-2) if n>=2 else 0
    if n==2: g.B(0,1,16,True)
    else: dct_stages(g,n-1)
    for i in range(n2): g.B(n1+i,n0-1-i,32-brev(5,n1+i))
    if n>=3:
        n3=1<<(n-3)
        for i in range(n3):
            for j in range(2): g.H(n1+4*i+2*j, n1+1+4*i+2*j, j)
        if n==5:
            for i in range(2):
                for j in range(2): g.B(n0-n+3-n2*j-4*i, n1+n-4+n2*j+4*i, 28-16*i+56*j, True)
            for i in range(2):
                for j in range(4): g.H(n1+n3*j+i, n1+n2-5+n3*j-i, j&1)
        if n>=4:
            for i in range((1 if n==5 else 0)+1):
                for j in range(2): g.B(n0-n+2-i-n2*j, n1+n-3+i+n2*j, 24+48*j, True)
            for i in range(2*n-7+1):
                for j in range(2): g.H(n1+n2*j+i, n1+n2-1+n2*j-i, j&1)
        for i in range(n3): g.B(n0-n3-1-i, n1+n3+i, 16, True)
    for i in range(n1): g.H(i, n0-1-i)

def dct(g,n):
    g.t=[g.t[brev(n,i)] for i in range(1<<n)]
    dct_stages(g,n)

def adst_input(g,length):
    c=list(g.t)
    for i in range(length//2):
        g.t[2*i]=c[length-1-2*i]; g.t[2*i+1]=c[2*i]

def adst4(g):
    t=list(g.t)
    S1,S2,S3,S4=5283,9929,13377,15212
    s0=g.new(g.mul(t[0],S1)); s1=g.new(g.mul(t[0],S2)); s2=g.new(g.mul(t[1],S3)); s3=g.new(g.mul(t[2],S4))
    s4=g.new(g.mul(t[2],S1)); s5=g.new(g.mul(t[3],S2)); s6=g.new(g.mul(t[3],S4))
    s7=g.new('(%s - %s + %s) * T.Create(%d)'%(t[0],t[2],t[3],S3))
    x0=g.new('%s + %s + %s'%(s0,s3,s5)); x1=g.new('%s - %s - %s'%(s1,s4,s6))
    g.t=[g.new('T.Round14(%s + %s)'%(x0,s2)), g.new('T.Round14(%s + %s)'%(x1,s2)), g.new('T.Round14(%s)'%s7), g.new('T.Round14(%s + %s - %s)'%(x0,x1,s2))]

def adst8(g):
    adst_input(g,8)
    for i in range(4): g.Sb(2*i,1+2*i,30-8*i)
    for i in range(4): g.Sh(i,4+i)
    for i in range(2): g.Sb(4+3*i,5+i,24-16*i)
    for i in range(2): g.Sh(4+i,6+i)
    for i in range(2): g.H(i,2+i)
    for i in range(2): g.B(2+4*i,3+4*i,16,True)
    c=list(g.t)
    for a in range(2):
        for b in range(2):
            for d in range(2): g.t[4*a+2*b+d]=c[4*(d^b)+2*(b^a)+a]
    for i in range(4): g.neg(1+2*i)

def adst16(g):
    adst_input(g,16)
    for i in range(8): g.Sb(2*i,1+2*i,31-4*i)
    for i in range(8): g.Sh(i,8+i)
    for i in range(4): g.Sb(8+2*i,9+2*i,28-16*i)
    for i in range(4): g.Sh(8+i,12+i)
    for i in range(4): g.H(i,4+i)
    for i in range(2):
        for j in range(2): g.Sb(4+8*i+3*j,5+8*i+j,24-16*j)
    for i in range(2):
        for j in range(2): g.Sh(4+8*j+i,6+8*j+i)
    for i in range(2):
        for j in range(2): g.H(8*j+i,2+8*j+i)
    for i in range(2):
        for j in range(2): g.B(2+4*j+8*i,3+4*j+8*i,48+64*(i^j))
    c=list(g.t)
    for a in range(2):
        for b in range(2):
            for cc in range(2):
                for d in range(2): g.t[8*a+4*b+2*cc+d]=c[8*(d^cc)+4*(cc^b)+2*(b^a)+a]
    for i in range(2):
        for j in range(2): g.neg(1+12*j+2*i)

out=['''using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo.Vp9;

// Generated by tools/gen-vp9-butterflies.py.\n// The butterfly steps of VP9 specification 8.7.1 written out, one method for each transform and length, over lanes that
// each hold one row or column. The steps are those Vp9InverseTransform runs one at a time.
internal static class Vp9Butterflies
{''']
HEAD='    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization%s)]\n    %s static void %s<T>(Span<T> t)\n        where T : struct, ITransformLanes<T>\n    {'

def body(g,lines,n):
    # a part reads what it uses from t and writes back what later parts read
    return '\n'.join(lines)

for name,n,fn in [('Dct4',4,lambda g:dct(g,2)),('Dct8',8,lambda g:dct(g,3)),('Dct16',16,lambda g:dct(g,4)),('Dct32',32,lambda g:dct(g,5)),('Adst4',4,adst4),('Adst8',8,adst8),('Adst16',16,adst16)]:
    g=G(n); fn(g)
    final=['        t[%d] = %s;'%(i,g.t[i]) for i in range(n)]
    loads=['        T v%d = t[%d];'%(i,i) for i in range(n)]
    if n<16:
        out.append(HEAD%('', 'public', name)); out.append('\n'.join(loads+g.lines+final)); out.append('    }\n'); continue
    # every value gets a slot in a scratch span so that parts can share it
    LIMIT=48
    defs=[re.match(r'\s*T (\w+) = (.*);',l).groups() for l in g.lines]
    allnames=['v%d'%i for i in range(n)]+[d[0] for d in defs]
    parts=[defs[i:i+LIMIT] for i in range(0,len(defs),LIMIT)]
    used=[set(re.findall(r'\b[vx]\d+\b',' '.join(e for _,e in p))) for p in parts]
    finals=set(g.t)
    slot={}
    for name_ in allnames:
        if name_.startswith('v'):
            slot[name_]=int(name_[1:]); continue
    nxt=n
    part_of={d[0]:k for k,p in enumerate(parts) for d in p}
    for x,k in part_of.items():
        if x in finals or any(x in used[j] for j in range(len(parts)) if j!=k):
            slot[x]=nxt; nxt+=1
    calls=[]
    for k,p in enumerate(parts):
        local={d[0] for d in p}
        lines=['        T %s = s[%d];'%(u,slot[u]) for u in sorted(used[k]-local, key=lambda z:slot[z])]
        for x,e in p:
            lines.append('        T %s = %s;'%(x,e))
        lines+=['        s[%d] = %s;'%(slot[x],x) for x,_ in p if x in slot]
        out.append(HEAD.replace('(Span<T> t)','(Span<T> s)')%(' | MethodImplOptions.NoInlining','private','%sPart%d'%(name,k+1))); out.append('\n'.join(lines)); out.append('    }\n')
        calls.append('        %sPart%d(s);'%(name,k+1))
    out.append(HEAD%('', 'public', name))
    pre=['        // Each slot is written before it is read, so the scratch values need no zeroing.', '        Unsafe.SkipInit(out %sBuffer<T> buffer);'%name, '        Span<T> s = buffer;', '        t[..%d].CopyTo(s);'%n]
    out.append('\n'.join(pre+calls+['        t[%d] = s[%d];'%(i,slot[g.t[i]]) for i in range(n)])); out.append('    }\n')
    out.append('    [InlineArray(%d)]\n    private struct %sBuffer<T>\n    {\n        private T _first;\n    }\n'%(nxt,name))
out[-1]=out[-1].rstrip()
out.append('}')
open(D+'Vp9Butterflies.cs','w').write('\n'.join(out)+'\n')
