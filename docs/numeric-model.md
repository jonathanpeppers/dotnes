# Integer storage and arithmetic

.NES targets a byte/word 6502 backend, not a CLR runtime. A C# `int` must not
silently become an eight-bit accumulator, nor does choosing this target redefine
`int` as a sixteen-bit type.

## Scalar values

| Type | Range | Storage |
| --- | --- | --- |
| `byte` | 0 to 255 | One byte |
| `sbyte` | -128 to 127 | One byte, sign-extended when widened |
| `ushort` | 0 to 65535 | Two bytes |
| `short` | -32768 to 32767 | Two bytes, signed |
| `int` local | A statically proven byte/word range | Compact storage only when the range is proven |

Used unsupported primitive locals, static fields and captured variables are
diagnosed before storage allocation. In particular, `uint` does not implicitly
become a word, and static or closure `int` fields do not inherit the compact-range
exception for Int32 locals. Conflicting same-name static field types are diagnosed
rather than guessing their storage width; rename the fields to disambiguate them. A later
explicit conversion cannot repair bytes already lost in unsupported storage.
Boolean locals and static fields retain their one-byte logical representation.

Local signatures, rather than the initializer's current value, determine signedness.
An unsigned word local can retain compact byte storage when every assignment
explicitly truncates to `byte` and its address is not exposed. Signed word locals
remain word-sized so a narrowed value such as 255 is not later sign-extended
from its low byte. The software stack and local frame accounting must still
preserve every byte of a live word across calls.

Supported captured scalar variables retain their declared numeric types through
closure loads, arithmetic, comparisons and returns. Word stores use the actual
runtime operand, or the original full literal, rather than a byte-sized tracking
value. Byte fields do not inherit a previous operand's high-register state.
Static and captured enums decoded to `short`/`ushort` allocate the same two bytes
that their typed loads consume; this is not a separate enum calling convention.
Enums backed by `long`/`ulong` remain unsupported storage and are diagnosed.

Conversions to `byte`/`sbyte` retain the low eight bits, and conversions to
`ushort`/`short` retain the low sixteen bits. Widening a signed byte sign-extends;
widening an unsigned byte zero-extends. For example, `(ushort)(sbyte)-1` is 65535,
not 255. `checked` arithmetic is not an alternative implementation of overflow
exceptions on the NES.

C# promotes small operands before comparing them. Signed comparisons therefore
cannot be implemented as unsigned byte comparisons or by inspecting only the
6502 subtraction's negative flag. In particular, `-128 < 127` and
`(short)-1 < (ushort)65535` are both true. Word addition/subtraction must propagate
carry/borrow before an explicit narrowing conversion.

Unsigned word comparisons, including comparisons against constants or bytes,
use both bytes when producing a Boolean value. For example, a stored result of
`value < 256` is false when the `ushort` value is 300. Existing complete-word immediate branch forms keep
their specialized lowering; materialized Boolean results do not use a byte-only
comparison as a substitute.

Unary negation and bitwise complement operate on both word bytes and retain signed
provenance through comparisons and calls. Their original promoted range is also
validated: `-ushortValue`, `~ushortValue`, and negating an arbitrary `short` can
need more than the supported signed/unsigned word range. An explicit word cast
requests wrapping; a later shift or comparison cannot recover discarded sign bits.

Signed right shifts with constant counts preserve the sign. Shift counts use
the C# low-five-bit mask. Runtime-count signed right shifts produce an actionable
diagnostic rather than being emitted as logical shifts.
The unsigned right-shift operator `>>>` on a signed operand requires its CLR
32-bit promotion and is diagnosed instead of shifting only its narrow storage.
An explicit byte/ushort conversion before `>>>` requests different, supported
narrow unsigned semantics.

Byte sums preserve their promoted carry before a right shift or division:
`(byte)((a + b) / 2)` and `(byte)((a + b) >> 1)` both produce 210 for
runtime bytes 200 and 220. A `ushort + ushort` expression can instead need
seventeen bits. If those bits remain observable, the compiler diagnoses that
unsupported result **before** inserting temporary spill storage. A final byte
cast does not authorize losing carry before a shift or comparison.

Addition/subtraction of two proven unsigned-byte operands automatically uses
compact full-width emission. The 6502 low-byte carry/borrow constructs the complete
high byte directly, replacing generic word scratch traffic. For example,
`int index = 8 + offset` still produces 263 when byte `offset` is 255, not 7.
Operand reconstruction must pass the existing purity, single-use, live-value,
and branch-entry checks; signed/word operands and unproven expressions keep their
generic path. This is not range-based narrowing of `int` indexes or a new calling
convention, and it does not bypass the separate byte-helper native-code barrier.
It applies in both ROM builds and the in-memory compiler API without a setting.

Runtime-count unsigned right shifts also preserve a proven byte sum's ninth bit.
An explicit word conversion before the shift defines wrapping: for example,
`(byte)((ushort)(value + 1) >> count)` produces 128 for byte `value = 255`
and `count = 1`. Every arithmetic stage must preserve the required word bits;
an already-truncated intermediate cannot be widened afterward to recover them.
Promoted left shifts whose observable results need more than a word are diagnosed,
including a later right shift that would bring those bits back into a byte.

User-defined scalar parameters support `byte` and `sbyte`; all other decoded
primitive parameter types are rejected, even when the method does not read the
argument. An unsupported parameter reports its method, index and type. Arrays
and closure references use their separate lowering. Word returns retain
both bytes, including signed extension from a byte-sized source.

By-value byte/sbyte parameters can be reassigned, incremented, and used in
compound assignments. Stores update the current software-stack argument slot,
not the caller's variable. Postfix expressions snapshot the old value when it
remains live across an argument store, including nested call arguments.
Live controller-poll results also use normal snapshots when an argument
assignment intervenes, rather than the specialized constant-mask reload path.
An assignment that consumes a controller result cannot reuse its provenance
for an unrelated later mask.
Byte loop bounds and comparisons between a parameter and another runtime byte
use the actual operands rather than compile-time placeholder values.
This includes computed bytes such as `(byte)(fraction + increment) < fraction`:
the comparison observes the wrapped byte, and calls are evaluated exactly once.
A computed left operand can stay in the accumulator across a pure parameter
load; a computed right operand requires preserving the earlier parameter value.
This does not introduce a static parameter home or relax the byte-helper
optimization's native-code/reentrancy guards.

Contiguous array reads of the form `value = data[8 + index]` avoid redundant
operand/result snapshots when the arithmetic uses only local or constant
operands and the result is immediately stored to a local. The generated index
still uses its full promoted storage width; this is not an eight-bit index
range assumption. Calls, intervening stores, live outer operands, and branch
entries keep the general materialization path.

For a fixed RAM array and a byte local, a contiguous read such as
`value = data[index + 8]` can fold the constant displacement into the 6502
absolute-indexed address. Addressing carries into the high byte: byte index 255
still addresses element 263. Subtraction adjusts the base with its borrow, and
an explicit byte conversion keeps its separate wrapping behavior. The compiler
requires a single fixed allocation, immediate result storage, and no intervening
effects or branch entries; it does not infer an eight-bit range for the promoted
index.

## Byte call lowering

An evaluated byte argument remains distinct when a later argument reloads a
saved local or parameter, including either used inside a later arithmetic expression.
Ordinary managed and extern calls snapshot such live operands at
their original IL evaluation points, then reload them in parameter order.
The default-path `rect_overlap` and `sprite_overlap` helpers use the same
preservation rules.
This preserves side effects and optional argument slots without relying on
named-argument syntax or reevaluating a call. Extern calls retain the cc65
software-stack convention, including Boolean arguments and a word-sized final
argument in A:X. Managed Boolean parameters remain unsupported; this does not
expand the managed scalar signature rules.

When the last parameter of a neslib or extern call is 16-bit (`ushort`, `short`,
`char`, or a neslib `uint`/`int` size), the argument travels in A:X even if its
value is narrow. Byte and Boolean arguments (constants 0-255, byte locals,
fields, and byte-returning calls) are zero-extended with `LDX #$00`. `sbyte`
arguments are sign-extended. Without this, X keeps a stale high byte, as in
`vram_adr(0)`, `set_scroll_x(0)`, or `one_vram_buffer(t, 0x40)` (dotnes#642).
The decision uses the callee's declared parameter type and the argument's
inferred type. Earlier 16-bit arguments are not widened yet.

Ordinary builds batch contiguous, single-use byte arguments into their existing
software-stack layout when a complete frame can be constructed safely. Earlier
arguments retain their declared order and the last argument is still passed in
A. Compiler-only entry labels bypass the redundant callee push; the original
entry remains available to native callers. Forwarded arguments account for the
entire newly reserved frame. Inlined cleanup uses the existing runtime
instructions, including their carry, wrap, register, and flag behavior.

Small pure byte-returning expressions can be inlined when each byte argument is
read exactly once, in declaration order. Calls, stores, branches, address-taking,
variable shifts, and live outer operands prevent this rewrite. Promoted
arithmetic is still checked and lowered at its required width; inlining is not
permission to narrow an intermediate result.

After nonconstant expression inlining changes a method, its newly allocated
scalar snapshots can reuse slots with the same type and signedness when
control-flow liveness proves they do not overlap. Authored locals, reference
aliases, and snapshots from earlier lowering passes are excluded. Methods
without nonconstant inlining retain their existing allocation; constant folding
alone does not enable this cleanup.

A void leaf can omit a redundant single-byte parameter slot when its only
parameter use immediately captures the value into existing local or field
storage. Internal RAM accesses must stay within allocated local/static storage;
software-stack space and all RAM mirrors retain the frame. The proof also rejects
opaque calls, stack access,
indirect/indexed memory operations, and branches back into that capture. The
existing storage is not moved or shared, native callers still supply A, and the
software stack remains balanced. This is separate from the opt-in byte-helper
home-allocation pass and does not relax that pass's native-code guards.

## Return and address semantics

User-defined and extern primitive returns support `byte`, `sbyte`, `short`, `ushort`,
`bool` and `void`. Int32/UInt32 and other unsupported primitive return signatures are
diagnosed before emission; the compact-range exception for Int32 **locals** does
not change the user-method return ABI.

Generic scalar `ref`/`out` and address-taking operations are diagnosed: the existing
managed-address lowering is for struct and closure access, not a scalar pointer ABI.
Use byte/sbyte value parameters or explicit native memory interfaces instead.

Signed division by a positive power-of-two constant truncates toward zero, including for negative
operands. Other signed divisors and signed remainder produce diagnostics rather
than using unsigned routines. Unsigned word division and remainder support
positive constant divisors from 1 through 65535, retaining the full quotient and
remainder. Nonzero runtime `byte` divisors are supported for byte and word
dividends; runtime word divisors produce an actionable diagnostic. Runtime
divisors must be nonzero. The backend does not implement CLR divide-by-zero
exceptions; its full-width division routine traps zero in a labeled fault loop.
Check the divisor before `/` or `%` when zero is possible. A zero constant word
divisor is diagnosed.
Word multiplication preserves both bytes for
runtime byte operands (255 times 3 is 765), including values held across calls.
An explicit final `byte` conversion retains the low eight bits. Conditional
operands and mixed byte/word multiplication preserve the selected values and
their source signedness before that conversion; a runtime `ushort` 300 times a
`byte` 3 therefore narrows to 132, not zero. Runtime remainder uses the actual
divisor even when the compiler's value tracking retains an earlier power-of-two
assignment or loop increment.
Explicit word conversions can request the low sixteen bits of a larger product;
otherwise an observable wider product is diagnosed. Word-width demand also
propagates through bitwise operations, so `(ushort)((value << 4) | 1)` retains
the high byte rather than widening an already truncated byte result.
This numeric work does not add a general 32-bit arithmetic runtime.

Conditional values are materialized without treating generated temporary
conversions as source-requested truncation. Their original incoming ranges still
govern arithmetic. A mixed signed/unsigned conditional can need seventeen bits
even when each arm separately fits a word; narrow explicitly before observing it
only if wrapping is intended. When a merged operand cannot be represented, an
actionable diagnostic identifies the operation. Distinct conditional stores to
byte/word locals remain supported; instruction adjacency alone is never a range
proof.

Converted local, field and byte-parameter operands of `peek`/`poke` retain their
source width and signedness through shared argument materialization, including
compound values held across calls. The original source ranges are checked before
either memory-address or expression spills introduce synthetic conversions;
those generated conversions cannot authorize a wider intermediate.

## `int` is not an arbitrary-width accumulator

The backend does not provide full 32-bit local arithmetic. It accepts `int`
locals when it can prove that all assigned values fit its byte/word
representation. Proofs include primitive source ranges, explicit narrow
conversions, constant masks, and canonical bounded increasing counters:

```csharp
for (int index = 0; index < 10; index++)
    poke(0x6000, (byte)index);
```

Unknown or cyclic assignments without a supported bound do not establish such a
proof. Taking an Int32 local's address also prevents compaction: an initializer
or loop bound does not constrain indirect writes through `ref`/`out`.
For example, the following must not silently lose the carry from 250 + 20:

```csharp
int total = 0;
while (true)
{
    total += peek(0x6000);
    total += 20;
}
```

This produces a `TranspileException` identifying the method, local and IL offset.
When the project has a portable or embedded PDB, `dotnet build` reports arithmetic
errors like this one at the C# source line.
Use an explicit supported storage type only when its range and truncation
semantics match the program's intent:

```csharp
ushort total = 0;
while (true)
{
    total = (ushort)(total + peek(0x6000));
    total = (ushort)(total + 20);
}
```

This example deliberately wraps at 65536; it is **not** equivalent to unrestricted
`int` accumulation. Ordinary IL `int` promotion inside explicitly narrowed
byte/word expressions is not itself grounds for rejecting a program.
