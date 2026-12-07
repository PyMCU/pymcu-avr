/*
 * -----------------------------------------------------------------------------
 * PyMCU Compiler (pymcuc)
 * Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
 *
 * SPDX-License-Identifier: MIT
 *
 * -----------------------------------------------------------------------------
 * SAFETY WARNING / HIGH RISK ACTIVITIES:
 * THE SOFTWARE IS NOT DESIGNED, MANUFACTURED, OR INTENDED FOR USE IN HAZARDOUS
 * ENVIRONMENTS REQUIRING FAIL-SAFE PERFORMANCE, SUCH AS IN THE OPERATION OF
 * NUCLEAR FACILITIES, AIRCRAFT NAVIGATION OR COMMUNICATION SYSTEMS, AIR
 * TRAFFIC CONTROL, DIRECT LIFE SUPPORT MACHINES, OR WEAPONS SYSTEMS.
 * -----------------------------------------------------------------------------
 */

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PyMCU.Backend.Analysis;
using PyMCU.Common.Models;
using PyMCU.IR;
using IrBinOp = PyMCU.IR.BinaryOp;
using IrUnOp = PyMCU.IR.UnaryOp;

namespace PyMCU.Backend.Targets.AVR;

public class AvrCodeGen(DeviceConfig cfg) : CodeGen
{
    private int _loopCounter = 0;
    private readonly List<AvrAsmLine> _assembly = [];
    private Dictionary<string, int> _stackLayout = new();
    private Dictionary<string, int> _varSizes = new();
    private Dictionary<string, string> _regLayout = new();
    private Dictionary<string, string> _tmpRegLayout = new();
    private readonly HashSet<string> _allTmpRegNames = [];
    // Labels of the subroutines the inline-expansion outliner carved out of a function body.
    // Such a subroutine is a continuation of its caller, not a function: it may leave its
    // result in ANY register the allocator picked, so the peephole's calling-convention
    // assumptions (nothing scratch is live across a RET) do not hold at its RET.
    private readonly HashSet<string> _outlinedSubroutines = [];
    // Targets of the calls the register allocator never keeps a temp across (an IR Call, a GC
    // allocation, the shadow-stack push, a 32-bit division). R16:R17 are dead after one of
    // these; after any other CALL (the rest of the math runtime, a delay subroutine, an
    // outlined region) a temp can still be live.
    private readonly HashSet<string> _clobberingCallTargets = [];

    // Last non-inline source position seen while walking the IR, for backend refusals.
    private string _lastSourceFile = "";
    private int _lastSourceLine;

    /// <summary>
    /// A backend refusal, carrying the source position if one has been seen. The CLI prints
    /// only the message unless -v is given, so anything the reader needs has to be in it.
    /// </summary>
    private NotSupportedException Unsupported(string message)
        => new(string.IsNullOrEmpty(_lastSourceFile)
                   ? message
                   : $"{_lastSourceFile}:{_lastSourceLine}: {message}");
    private readonly HashSet<int> _usedExnCodes = [];
    private HashSet<string> _varIsFloat = new();
    private readonly Dictionary<string, List<int>> _flashArrayPool = new();

    // Byte length of each flash table, collected before any function is compiled. A load can
    // be emitted in a function that is compiled before the FlashData instruction is seen, so
    // the pool itself is not a reliable size oracle at that point.
    private readonly Dictionary<string, int> _flashArraySizes = new();
    // Maps function name → list of parameter sizes (in bytes) for correct call-site arg loading.
    private Dictionary<string, List<int>> _functionParamSizes = new();
    // RFC 0009 section 10: argument indexes that carry a union member tag byte
    // (Function.TagParams). Null for an ordinary signature. Call sites and the
    // callee prologue assign argument locations with the same set.
    private Dictionary<string, HashSet<int>?> _functionTagParams = new();
    private Dictionary<string, DataType> _functionReturnTypes = new();

    // @extern symbols: these calls cross into avr-gcc-compiled code, which lays a 32-bit
    // first argument (and a 32-bit return) out the other way round from PyMCU's own convention.
    private readonly HashSet<string> _externSymbols = new();
    private int _labelCounter;
    private Function? _currentFunction;
    // R2-R15 registers used as variable homes program-wide (incl. high byte of 16-bit homes).
    // An ISR prologue pushes all of them and TrimIsrContextSave takes back the ones this
    // handler's body provably never touches.
    private List<string> _isrHomeRegs = new();
    private List<string> _allPoolHomeRegs = new();
    // For a pool register that is half of a 16-bit home, the other half. Touching either half
    // means the home is live, so both are saved together.
    private readonly Dictionary<int, int> _isrHomePartner = new();
    // The subset actually saved by the current ISR's prologue, restored by its epilogue.
    private List<string> _isrExtraSaves = new();
    private int _maxStaticUsage; // total static SRAM used by StackAllocator; set in Compile()
    private int _bssSize;
    private int _argSpillBytes;  // bytes of the fixed SRAM region for >R16..R25 overflow arguments
    private bool _needsGc;      // mirrors program.NeedsGc for use in CompileFunction
    private bool _usesRefPayloads;  // mirrors program.UsesRefPayloads for EmitGcRuntime
    private int _gcPushSites;         // EmitShadowStackPush call sites emitted; 0 => strip _gc_ss_push
    private List<string> _gcRefGlobals = new();  // GC_REF global slots: permanent GC roots
    // A Return in the entry function survived the optimizer's CFG pass, so the
    // program has at least one reachable ending: emit the shared __pymcu_halt
    // block those returns jump to. Never set for a body that cannot fall
    // through (its appended Return is deleted as unreachable), which is what
    // keeps never-ending programs byte-identical.
    private bool _needsHalt;

    // True while emitting an outlined inline-expansion body (the pendingSubroutines
    // tail of CompileFunction). Such a body is a real subroutine reached by RCALL:
    // a Return or terminal SignalError inside it must keep its RET -- it exits back
    // to the call site, not out of the program.
    private bool _inOutlinedBody;

    // ── PGO block map (--emit-blockmap) ─────────────────────────────────────
    // IR block boundaries and conditional-jump markers recorded in emission
    // order, keyed by MIR label. _pgob_N branch markers are real asm labels so
    // they reach the ELF symtab for post-link address resolution; the peephole
    // only removes unreferenced L./L_-prefixed labels, never these.
    private readonly List<(string Function, string Label, bool Entry, int Seq)> _pgoBlocks = new();
    private readonly List<(int Id, string Function, string Sym, string Taken, int Seq)> _pgoBranches = new();
    private int _pgoSeq;
    private int _pgoBranchCounter;
    // The emitted container a recorded boundary belongs to: the function name,
    // or the _pymcu_outline_N subroutine label while inside an outlined body.
    private string _pgoContainer = "";

    // Divmod fusion (per function): __div16 already produces both quotient (R24:R25)
    // and remainder (R26:R27). When the same dividend is divided AND mod'd by the same
    // divisor in one basic block (the decimal-print digit loop: r = v % 10; v = v // 10),
    // the pair collapses to a single __div16 call. _divModFuse maps the primary Binary
    // (where the call is emitted) to the two result destinations; _divModSkip holds the
    // secondary Binary, which emits nothing. Reference identity, rebuilt each function.
    private Dictionary<Binary, (Val Quot, Val Rem)> _divModFuse =
        new(ReferenceEqualityComparer.Instance);
    private HashSet<Binary> _divModSkip = new(ReferenceEqualityComparer.Instance);

    // Byte-pack fusion (per function): reconstructing a 16-bit value from two bytes --
    // result = (hi << 8) | lo  (or + lo) -- is just "low byte = lo, high byte = hi", but
    // the generic widen+shift+add lowering spends ~10 instructions on it. Every 16-bit
    // sensor read (ADC ADCH/ADCL, BMP280, DHT, ...) hits this. _bytePackFuse maps the
    // combining Binary (Add/BitOr, where the packed value is emitted) to the (hi, lo)
    // byte sources; _bytePackSkip holds the now-dead `hi << 8` shift.
    private Dictionary<Binary, (Val Hi, Val Lo)> _bytePackFuse =
        new(ReferenceEqualityComparer.Instance);
    private HashSet<Binary> _bytePackSkip = new(ReferenceEqualityComparer.Instance);

    // Constant-delay outlining: how many surviving call sites lower to each busy-loop
    // (count, width) pair, and which of those pairs actually got a shared subroutine
    // emitted. The width is part of the key: two delays can land on the same count at
    // different widths (loops = cycles/(regs+2)), and each needs its own body.
    private readonly Dictionary<(ulong Loops, int Regs), int> _delaySiteCensus = new();
    private readonly SortedSet<(ulong Loops, int Regs)> _emittedDelaySubs = [];

    private string MakeLabel(string prefix = ".L") => $"{prefix}_{_labelCounter++}";
    private static string GetHighReg(string reg) => "R" + (int.Parse(reg[1..]) + 1);

    // If the value is resident in an allocated home register (named-var R4-R15 pool or
    // R16/R17 temporary pool), return that register's low byte; otherwise null. Used by
    // reg-reg ALU emitters to consume the operand directly instead of staging it through
    // R18. Reading a register as the second ALU operand never clobbers it, so this is
    // safe for both pools.
    private string? OperandHomeReg(Val v)
    {
        var name = v switch { Variable x => x.Name, Temporary t => t.Name, _ => null };
        if (name == null) return null;
        if (_regLayout.TryGetValue(name, out var r)) return r;
        if (_tmpRegLayout.TryGetValue(name, out var r2)) return r2;
        return null;
    }
    private string Mnemonic(string m)
        => (m is "CALL" or "JMP") && !HasJmpCall() ? "R" + m : m;

    private void Emit(string m) => _assembly.Add(AvrAsmLine.MakeInstruction(Mnemonic(m)));
    private void Emit(string m, string o1) => _assembly.Add(AvrAsmLine.MakeInstruction(Mnemonic(m), o1));
    private void Emit(string m, string o1, string o2) => _assembly.Add(AvrAsmLine.MakeInstruction(Mnemonic(m), o1, o2));
    private void EmitLabel(string l) => _assembly.Add(AvrAsmLine.MakeLabel(l));
    private void EmitComment(string c) => _assembly.Add(AvrAsmLine.MakeComment(c));
    private void EmitRaw(string t) => _assembly.Add(AvrAsmLine.MakeRaw(t));

    private string ResolveAddress(Val val)
    {
        switch (val)
        {
            case Constant c:
                return $"{c.Value & 0xFF}";
            case MemoryAddress mem:
                return $"0x{mem.Address:X4}";
            default:
            {
                var name = val switch { Variable v => v.Name, Temporary t => t.Name, _ => "" };
                return AsmSymbol(name);
            }
        }
    }

    // IR names carry characters avr-as cannot take in a symbol -- `$` (the
    // RFC 0009 `<name>$tag` union-tag slot) is a statement separator to it.
    // The rename map keeps the emitted spelling injective: `x$tag` becomes
    // `x_tag`, and a real `x_tag` that lands on the same spelling gets an
    // underscore prefix until its symbol is free again.
    private readonly Dictionary<string, string> _asmRenames = new();
    private readonly HashSet<string> _asmUsed = new();

    /// <summary>
    /// An assembler symbol from an IR name. Dots become underscores; a name that would
    /// start with a digit is prefixed so avr-as does not see <c>.equ 0</c> (unrolled
    /// <c>coeff__N</c> slots, or a shortening Replace that left a bare index).
    /// </summary>
    private string AsmSymbol(string name)
    {
        if (_asmRenames.TryGetValue(name, out var renamed)) return renamed;
        var s = name.Replace('.', '_').Replace('$', '_');
        if (s.Length == 0) return s;
        if (!(char.IsLetter(s[0]) || s[0] == '_'))
            s = "_v" + s;
        while (!_asmUsed.Add(s)) s = "_" + s;
        _asmRenames[name] = s;
        return s;
    }

    private static DataType GetValType(Val val) => val switch
    {
        FloatConstant => DataType.FLOAT,
        Variable v => v.Type,
        Temporary t => t.Type,
        MemoryAddress m => m.Type.SizeOf() > 1 ? m.Type : DataType.UINT8,
        FunctionRef => DataType.UINT16,  // Function word address is 2 bytes
        Constant { Value: > 65535 } => DataType.UINT32,
        Constant { Value: < -32768 } => DataType.INT32,
        Constant { Value: > 255 or < -128 } => DataType.UINT16,
        _ => DataType.UINT8,
    };

    // -------------------------------------------------------------------------
    // Soft-float helpers
    // -------------------------------------------------------------------------

    // Load a FLOAT value straight into the ABI's SECOND argument slot,
    // R18(B0/LSB):R19(B1):R20(B2):R21(B3/MSB), without going through R22:R25.
    //
    // Returns false when the value cannot be put there without a runtime call --
    // an integer source needs __floatsisf, which both reads and returns R22:R25
    // and clobbers R18:R21 on the way. Every other source (a constant, a register
    // home, a stack slot, a global) is four independent instructions that touch
    // nothing else, so the caller's first argument can already be sitting in
    // R22:R25 while this runs.
    //
    // What it replaces: load arg1 into R22:R25, MOV it four registers down, and
    // stack arg0 across all of that. Sixteen instructions where four will do, on
    // every float operation with a non-integer second operand. The float printer
    // spent about 120 bytes of its 510 on that shuffle alone (pymcu-avr#24).
    private bool TryLoadFloatIntoArg1(Val val)
    {
        val = IntegerLiteralAsFloat(val);
        if (val is FloatConstant fc)
        {
            uint bits = BitConverter.SingleToUInt32Bits((float)fc.Value);
            Emit("LDI", "R18", $"{bits & 0xFF}");
            Emit("LDI", "R19", $"{(bits >> 8) & 0xFF}");
            Emit("LDI", "R20", $"{(bits >> 16) & 0xFF}");
            Emit("LDI", "R21", $"{(bits >> 24) & 0xFF}");
            return true;
        }

        if (GetValType(val) != DataType.FLOAT) return false;

        var name = val switch { Variable v => v.Name, Temporary t => t.Name, _ => "" };

        if (!string.IsNullOrEmpty(name) && _regLayout.TryGetValue(name, out string? regBase))
        {
            int rn = int.Parse(regBase[1..]);
            // A float home never lands in R18-R21 (those are scratch, not in the
            // R2-R15 pool), so there is no overlap to order around.
            Emit("MOV", "R18", $"R{rn}");
            Emit("MOV", "R19", $"R{rn + 1}");
            Emit("MOV", "R20", $"R{rn + 2}");
            Emit("MOV", "R21", $"R{rn + 3}");
            return true;
        }

        if (!string.IsNullOrEmpty(name) && _stackLayout.TryGetValue(name, out int offset))
        {
            if (offset + 3 < 64)
            {
                EmitSlotLoad("R18", offset);
                EmitSlotLoad("R19", offset + 1);
                EmitSlotLoad("R20", offset + 2);
                EmitSlotLoad("R21", offset + 3);
            }
            else
            {
                int abs = RamStart() + offset;
                Emit("LDS", "R18", $"0x{abs:X4}");
                Emit("LDS", "R19", $"0x{abs + 1:X4}");
                Emit("LDS", "R20", $"0x{abs + 2:X4}");
                Emit("LDS", "R21", $"0x{abs + 3:X4}");
            }
            return true;
        }

        // A global float: only a named one has an address to load from. Anything
        // else here has no home this method can reach, so it takes the long way.
        if (val is not (Variable or Temporary or MemoryAddress)) return false;

        var addr = ResolveAddress(val);
        Emit("LDS", "R18", addr);
        Emit("LDS", "R19", $"{addr}+1");
        Emit("LDS", "R20", $"{addr}+2");
        Emit("LDS", "R21", $"{addr}+3");
        return true;
    }

    // An integer literal where a float is wanted is that float, known now. Converted at run
    // time it went through the integer path below, which types a Constant by the NARROWEST
    // width it asks GetValType for: -2 was loaded as the unsigned byte 254, so
    // `f: float = -2` stored 254.0, `v * -2` multiplied by 254 and `v > -4` compared with
    // 252 -- and a literal that did fit paid a __floatsisf call for a value it already had.
    private static Val IntegerLiteralAsFloat(Val val) =>
        val is Constant { Text: null } ic ? new FloatConstant(ic.Value) : val;

    // Load a FLOAT value into R22(B0/LSB):R23(B1):R24(B2):R25(B3/MSB).
    private void LoadFloatIntoRegs(Val val)
    {
        val = IntegerLiteralAsFloat(val);
        if (val is FloatConstant fc)
        {
            uint bits = BitConverter.SingleToUInt32Bits((float)fc.Value);
            Emit("LDI", "R22", $"{bits & 0xFF}");
            Emit("LDI", "R23", $"{(bits >> 8) & 0xFF}");
            Emit("LDI", "R24", $"{(bits >> 16) & 0xFF}");
            Emit("LDI", "R25", $"{(bits >> 24) & 0xFF}");
            return;
        }

        // If the source is an integer type, load it as int and convert to float.
        DataType srcType = GetValType(val);
        if (srcType != DataType.FLOAT)
        {
            // GCC __floatsisf: input int32 in R25:R24:R23:R22 (R22=LSB), result float in R25:R24:R23:R22.
            if (srcType.SizeOf() == 1)
            {
                LoadIntoReg(val, "R22", DataType.UINT8);
                if (IsSignedType(srcType))
                {
                    Emit("MOV", "R23", "R22");
                    Emit("LSL", "R23");
                    Emit("SBC", "R23", "R23"); // sign-extend: R23 = 0xFF if negative, 0x00 if positive
                    Emit("MOV", "R24", "R23");
                    Emit("MOV", "R25", "R23");
                }
                else
                {
                    Emit("CLR", "R23");
                    Emit("CLR", "R24");
                    Emit("CLR", "R25");
                }
            }
            else if (srcType.SizeOf() == 4)
            {
                // 32-bit: all four bytes ARE the argument, R22 (LSB) through R25. This case was
                // missing, so a uint32 fell through to the 16-bit path and its top half was
                // CLRed away: float(100000) came back as 34464.0, the low 16 bits, on a clean
                // build. An unsigned source also needs the unsigned helper, or every value
                // above 2^31 converts to a negative float.
                LoadIntoReg(val, "R22", DataType.UINT32);
            }
            else
            {
                // uint16 or int16: load into R22 (lo) : R23 (hi), sign/zero-extend R24:R25.
                LoadIntoReg(val, "R22", DataType.UINT16);
                if (IsSignedType(srcType))
                {
                    Emit("MOV", "R24", "R23");
                    Emit("LSL", "R24");
                    Emit("SBC", "R24", "R24"); // sign-extend: R24 = 0xFF if negative, 0x00 if positive
                    Emit("MOV", "R25", "R24");
                }
                else
                {
                    Emit("CLR", "R24");
                    Emit("CLR", "R25");
                }
            }
            EmitFloatRuntimeCall(srcType.SizeOf() == 4 && !IsSignedType(srcType)
                ? "__floatunsisf"
                : "__floatsisf");
            return;
        }

        var name = val switch { Variable v => v.Name, Temporary t => t.Name, _ => "" };

        // If the variable is register-allocated, load from those registers.
        if (!string.IsNullOrEmpty(name) && _regLayout.TryGetValue(name, out string? regBase))
        {
            int rn = int.Parse(regBase[1..]);
            Emit("MOV", "R22", $"R{rn}");
            Emit("MOV", "R23", $"R{rn + 1}");
            Emit("MOV", "R24", $"R{rn + 2}");
            Emit("MOV", "R25", $"R{rn + 3}");
            return;
        }

        if (!string.IsNullOrEmpty(name) && _stackLayout.TryGetValue(name, out int offset))
        {
            if (offset + 3 < 64)
            {
                EmitSlotLoad("R22", offset);
                EmitSlotLoad("R23", offset + 1);
                EmitSlotLoad("R24", offset + 2);
                EmitSlotLoad("R25", offset + 3);
            }
            else
            {
                int abs = RamStart() + offset;
                Emit("LDS", "R22", $"0x{abs:X4}");
                Emit("LDS", "R23", $"0x{abs + 1:X4}");
                Emit("LDS", "R24", $"0x{abs + 2:X4}");
                Emit("LDS", "R25", $"0x{abs + 3:X4}");
            }
            return;
        }

        // Global variable fallback
        var addr = ResolveAddress(val);
        Emit("LDS", "R22", addr);
        Emit("LDS", "R23", $"{addr}+1");
        Emit("LDS", "R24", $"{addr}+2");
        Emit("LDS", "R25", $"{addr}+3");
    }

    // Store R22:R23:R24:R25 into a FLOAT destination.
    private void StoreFloatFromRegs(Val dst)
    {
        var name = dst switch { Variable v => v.Name, Temporary t => t.Name, _ => "" };

        // If the destination is register-allocated, move into those registers.
        if (!string.IsNullOrEmpty(name) && _regLayout.TryGetValue(name, out string? regBase))
        {
            int rn = int.Parse(regBase[1..]);
            Emit("MOV", $"R{rn}", "R22");
            Emit("MOV", $"R{rn + 1}", "R23");
            Emit("MOV", $"R{rn + 2}", "R24");
            Emit("MOV", $"R{rn + 3}", "R25");
            return;
        }

        if (!string.IsNullOrEmpty(name) && _stackLayout.TryGetValue(name, out int offset))
        {
            if (offset + 3 < 64)
            {
                EmitSlotStore(offset, "R22");
                EmitSlotStore(offset + 1, "R23");
                EmitSlotStore(offset + 2, "R24");
                EmitSlotStore(offset + 3, "R25");
            }
            else
            {
                int abs = RamStart() + offset;
                Emit("STS", $"0x{abs:X4}", "R22");
                Emit("STS", $"0x{abs + 1:X4}", "R23");
                Emit("STS", $"0x{abs + 2:X4}", "R24");
                Emit("STS", $"0x{abs + 3:X4}", "R25");
            }
            return;
        }

        var addr = ResolveAddress(dst);
        Emit("STS", addr, "R22");
        Emit("STS", $"{addr}+1", "R23");
        Emit("STS", $"{addr}+2", "R24");
        Emit("STS", $"{addr}+3", "R25");
    }

    // Compile a binary operation where at least one operand is FLOAT.
    private void CompileFloatBinary(Binary b)
    {
        // GCC AVR float ABI: arg0 in R25:R24:R23:R22, arg1 in R21:R20:R19:R18, result in R25:R24:R23:R22.
        //
        // Load arg0 (Src1) into R22:R25, then put arg1 (Src2) in R18:R21. When arg1
        // can be loaded there directly that is all it takes. When it cannot -- an
        // integer source, which has to go through __floatsisf in R22:R25 -- arg0 is
        // stacked across the conversion and arg1 moved four registers down after it.
        LoadFloatIntoRegs(b.Src1);
        if (!TryLoadFloatIntoArg1(b.Src2))
        {
            Emit("PUSH", "R25");
            Emit("PUSH", "R24");
            Emit("PUSH", "R23");
            Emit("PUSH", "R22");
            LoadFloatIntoRegs(b.Src2);
            Emit("MOV", "R18", "R22");
            Emit("MOV", "R19", "R23");
            Emit("MOV", "R20", "R24");
            Emit("MOV", "R21", "R25");
            Emit("POP", "R22");
            Emit("POP", "R23");
            Emit("POP", "R24");
            Emit("POP", "R25");
        }

        bool isArith = b.Op is IrBinOp.Add or IrBinOp.Sub or IrBinOp.Mul
                       or IrBinOp.Div or IrBinOp.FloorDiv or IrBinOp.Mod or IrBinOp.Pow;
        if (isArith)
        {
            string routine = b.Op switch
            {
                IrBinOp.Add                     => "__addsf3",
                IrBinOp.Sub                     => "__subsf3",
                IrBinOp.Mul                     => "__mulsf3",
                IrBinOp.Div or IrBinOp.FloorDiv => "__divsf3",
                IrBinOp.Mod                     => "fmodf",
                IrBinOp.Pow                     => "powf",
                _ => throw Unsupported($"the AVR backend has no float lowering for {b.Op}")
            };
            // fmodf clobbers its second argument's registers, and the floored correction
            // below needs the divisor back, so stack it across the call.
            if (b.Op == IrBinOp.Mod)
                foreach (var r in new[] { "R21", "R20", "R19", "R18" }) Emit("PUSH", r);
            EmitFloatRuntimeCall(routine);
            // Python float `//` floors the quotient (toward -inf), not truncates. __divsf3 gives
            // true division; apply floorf() (avr-libc single-precision; the double-named `floor`
            // is not provided). This must happen before any float->int narrowing so e.g.
            // int(-7.0 // 2.0) == -4, not -3.
            if (b.Op == IrBinOp.FloorDiv) EmitFloatRuntimeCall("floorf");
            if (b.Op == IrBinOp.Mod) EmitFlooredRemainderFixup();
            var dstType = GetValType(b.Dst);
            if (dstType == DataType.FLOAT)
                StoreFloatFromRegs(b.Dst);
            else
            {
                // Result is float in R22:R25; the fix helper converts to int32 (R22=LSB).
                // The integer store layout is R24=b0,R25=b1,R22=b2,R23=b3: swap the
                // pairs via MOVW without clobbering - the old MOV pair overwrote the
                // high half before reading it, so a 32-bit destination received the
                // low word duplicated (uint32(3.25*100) stored 0x01450145).
                EmitFloatToIntCall(dstType);
                Emit("MOVW", "R18", "R24");
                Emit("MOVW", "R24", "R22");
                Emit("MOVW", "R22", "R18");
                StoreRegInto("R24", b.Dst, dstType);
            }
        }
        else
        {
            // Float comparison via GCC's libgcc soft-float compare routines.
            // __cmpsf2 returns 0xFF if arg0<arg1, 0x00 if arg0==arg1, 0x01 if arg0>arg1 --
            // but for an UNORDERED pair (either operand NaN) it answers 0x01, the same
            // byte as "greater". That is harmless for ==/!=/</<= (NaN correctly reads as
            // "not equal", "not less", "not less-or-equal" through those checks), but
            // >/>= read 0x01 as "greater", so `float('nan') > 1.0` answered True instead
            // of CPython's False (P2 AVR gaps bundle, item 5). __gtsf2/__gesf2 are
            // libgcc's OWN routines for those two operators, sharing __cmpsf2's byte
            // encoding for every ORDERED pair but answering 0xFF (unordered = "not
            // greater") instead of 0x01 for NaN -- the pairing GCC documents them for.
            string cmpSymbol = b.Op is IrBinOp.GreaterThan or IrBinOp.GreaterEqual
                ? (b.Op == IrBinOp.GreaterThan ? "__gtsf2" : "__gesf2")
                : "__cmpsf2";
            EmitFloatRuntimeCall(cmpSymbol);
            string trueLabel = MakeLabel("L_FCMP_T");
            string doneLabel = MakeLabel("L_FCMP_D");
            switch (b.Op)
            {
                case IrBinOp.Equal:        // true when R24 == 0x00
                    Emit("CPI", "R24", "0x00"); Emit("BREQ", trueLabel); break;
                case IrBinOp.NotEqual:     // true when R24 != 0x00
                    Emit("CPI", "R24", "0x00"); Emit("BRNE", trueLabel); break;
                case IrBinOp.LessThan:     // true when R24 == 0xFF (a < b)
                    Emit("CPI", "R24", "0xFF"); Emit("BREQ", trueLabel); break;
                case IrBinOp.LessEqual:    // true when R24 != 0x01 (covers 0x00 and 0xFF)
                    Emit("CPI", "R24", "0x01"); Emit("BRNE", trueLabel); break;
                case IrBinOp.GreaterThan:  // __gtsf2: true when R24 == 0x01 (a > b, ordered)
                    Emit("CPI", "R24", "0x01"); Emit("BREQ", trueLabel); break;
                case IrBinOp.GreaterEqual: // __gesf2: true when R24 != 0xFF (covers 0x00, 0x01)
                    Emit("CPI", "R24", "0xFF"); Emit("BRNE", trueLabel); break;
                default: throw Unsupported($"the AVR backend has no float lowering for {b.Op}. "
                    + "Reaching here with an arithmetic or bitwise operator means an earlier pass "
                    + "rewrote a float operation into one, which is a bug in that pass");
            }
            Emit("CLR", "R24");
            Emit("RJMP", doneLabel);
            EmitLabel(trueLabel);
            Emit("LDI", "R24", "1");
            EmitLabel(doneLabel);
            StoreRegInto("R24", b.Dst, DataType.UINT8);
        }
    }

    private static bool IsSignedType(DataType t) => t.IsSigned();

    // Turns fmodf's truncated remainder into Python's floored one, with the remainder in
    // R22:R25 and the divisor restored into R18:R21.
    //
    // Python's float `%` matches its `//`: the result takes the sign of the DIVISOR, so
    // -3.5 % 2.0 is 0.5 and 3.5 % -2.0 is -0.5. fmodf is truncated and takes the sign of
    // the dividend, giving -1.5 and 1.5 for those two. One correction closes the gap: when
    // the remainder is non-zero and its sign differs from the divisor's, add the divisor.
    //
    // Both tests are on the bit pattern, so no float comparison is needed. The sign is bit 7
    // of the high byte, and an EOR of the two high bytes leaves that bit set exactly when the
    // signs differ. The zero test has to ignore that bit, since -0.0 and +0.0 are both zero
    // and neither may be corrected; shifting it out and OR-ing the remaining three bytes
    // tests all 31 non-sign bits, subnormals included.
    //
    // R0 is the scratch: it is the AVR temporary register, and it is already in the list this
    // backend saves around an ISR. It cannot be R1, which every libgcc routine reads as zero.
    private void EmitFlooredRemainderFixup()
    {
        foreach (var r in new[] { "R18", "R19", "R20", "R21" }) Emit("POP", r);

        string done = MakeLabel("L_FMOD_D");
        Emit("MOV", "R0", "R25");
        Emit("EOR", "R0", "R21");       // bit 7 set <=> remainder and divisor disagree in sign
        Emit("SBRS", "R0", "7");
        Emit("RJMP", done);             // same sign: fmodf already floored
        Emit("MOV", "R0", "R25");
        Emit("LSL", "R0");              // drop the sign bit
        Emit("OR", "R0", "R24");
        Emit("OR", "R0", "R23");
        Emit("OR", "R0", "R22");
        Emit("BREQ", done);             // remainder is +-0.0: no correction, and no -0.0 result
        EmitFloatRuntimeCall("__addsf3");   // R22:R25 += R18:R21, both already in place
        EmitLabel(done);
    }

    // Calls into the soft-float runtime, routed so the T flag survives them.
    //
    // libgcc's float routines carry a sign bit through T (`BST`/`BLD`) and return with it in
    // whatever state their last operation left. That is allowed: T is not part of the AVR
    // calling convention. PyMCU's exception model uses T for "an error is in flight", and a
    // `try` body puts a `BRTS` after EVERY call it contains, because the callee's CanFail is not
    // known when the body is lowered. So a printed float armed the guard belonging to an
    // unrelated call, the raise three lines below it was never reached, and the program halted
    // with `E:RuntimeError` while its handler sat right there (#384).
    //
    // Each symbol gets one thunk that restores SREG after the call, so a call site costs four
    // cycles and no bytes. A program with no `BRTS` anywhere cannot observe T, and those keep
    // calling the runtime directly -- which is what leaves every program without exceptions
    // byte-identical.
    private readonly SortedSet<string> _floatThunks = new(StringComparer.Ordinal);
    private bool _programReadsTFlag;

    private static string FloatThunkName(string symbol) => "__pymcu_ts_" + symbol.TrimStart('_');

    private void EmitFloatRuntimeCall(string symbol)
    {
        if (!_programReadsTFlag) { Emit("CALL", symbol); return; }
        _floatThunks.Add(symbol);
        Emit("CALL", FloatThunkName(symbol));
    }

    // R0 is call-clobbered on both sides of this, so it is stacked rather than kept: the callee
    // may use it (the float routines do) and so may whoever called the thunk.
    private void EmitFloatThunks()
    {
        foreach (var symbol in _floatThunks)
        {
            EmitComment($"T-flag-safe call into {symbol} (#384)");
            EmitLabel(FloatThunkName(symbol));
            Emit("IN", "R0", "0x3F");
            Emit("PUSH", "R0");
            Emit("CALL", symbol);
            Emit("POP", "R0");
            Emit("OUT", "0x3F", "R0");
            Emit("RET");
        }
    }

    // Float -> integer, with the float already staged in R22:R25.
    //
    // __fixsfsi reads the result back as SIGNED int32, so it saturates at 0x80000000 for
    // anything from 2^31 up: uint32(3000000000.0) came back as 2147483648. The unsigned
    // helper is the one that covers the top half of the uint32 range, and it is chosen on
    // exactly the same condition as __floatunsisf on the way in (pymcu-avr#7).
    //
    // Only a 32-bit unsigned destination switches. A narrower unsigned destination keeps
    // __fixsfsi on purpose: the value is truncated from the int32 afterwards, and that is
    // what makes uint8(-3.5) come out as 253 rather than 0.
    private void EmitFloatToIntCall(DataType dstType)
    {
        EmitFloatRuntimeCall(dstType.SizeOf() == 4 && !IsSignedType(dstType)
            ? "__fixunssfsi"
            : "__fixsfsi");
    }

    // Returns true if the comparison should use signed branches (BRLT/BRGE).
    // Negative constants indicate a signed context even when type info is lost by folding.
    private static bool IsSignedComparison(Val src1, Val src2)
    {
        if (IsSignedType(GetValType(src1)) || IsSignedType(GetValType(src2))) return true;
        if (src1 is Constant c1 && c1.Value < 0) return true;
        if (src2 is Constant c2 && c2.Value < 0) return true;
        return false;
    }

    // Picks the division/modulo runtime routine. When `signed` is set, the floor
    // variant (__divs*/__mods*, Python semantics: quotient floors toward -inf and
    // the remainder takes the sign of the divisor) is used; otherwise the unsigned
    // core (__div*/__mod*). `wantMod` selects the modulo entry point.
    // The 32-bit routines use R16 as their loop counter without saving it, so the allocator
    // keeps no temp across them (AvrLinearScan.ClobbersTempPair) and the peephole may take the
    // call for the redefinition of R16:R17. The 8/16-bit ones save the pair.
    private void EmitDivModCall(string routine, bool is32)
    {
        if (is32) _clobberingCallTargets.Add(routine);
        Emit("CALL", routine);
    }

    private static string DivModRoutine(bool wantMod, bool is32, bool is16, bool signed)
    {
        string sz = is32 ? "32" : is16 ? "16" : "8";
        return $"__{(wantMod ? "mod" : "div")}{(signed ? "s" : "")}{sz}";
    }

    private void EmitBranch(string cond, string target)
    {
        var inv = new Dictionary<string, string>
        {
            { "BREQ", "BRNE" }, { "BRNE", "BREQ" }, { "BRLT", "BRGE" }, { "BRGE", "BRLT" },
            { "BRCS", "BRCC" }, { "BRCC", "BRCS" }, { "BRLO", "BRSH" }, { "BRSH", "BRLO" },
            { "BRTS", "BRTC" }, { "BRTC", "BRTS" },  // T-flag branches (error propagation)
        };
        string inverted = inv.GetValueOrDefault(cond, cond);
        string skip = MakeLabel("L_BR_SKIP");
        Emit(inverted, skip);
        Emit("RJMP", target);
        EmitLabel(skip);
    }

    // Integer-argument register assignment. Each argument takes a 2-register slot (1- or 2-byte
    // values) or a 4-register block (32-bit), allocated from R25 downward so a wide argument no
    // longer collides with a previous one (the old fixed [R24,R22,R20,R18] spacing assumed every
    // arg was <= 2 bytes, so `f(u8, u32)` loaded the u32 into R22:R23:R24:R25 and clobbered arg0).
    // A 32-bit FIRST arg keeps the R24-anchored PyMCU layout (byte0=R24, byte2=R22); a lower 32-bit
    // arg is contiguous from its base. Returns the base register (as passed to LoadIntoReg) per arg.
    // Caller and callee must use this identically. Floats keep their own special-casing.
    //
    // cAbi anchors that first 32-bit argument at R22 instead, which is what avr-gcc expects
    // (byte0=R22 .. byte3=R25). PyMCU's own layout has the two 16-bit halves the other way round,
    // so an @extern call that used it handed C a uint32_t with its halves swapped. Only the base
    // of that one slot differs: the registers each argument occupies are the same either way.
    private static List<string> ArgBaseRegs(IReadOnlyList<int> sizes, bool cAbi = false)
    {
        var bases = new List<string>(sizes.Count);
        int top = 25;
        foreach (int sz in sizes)
        {
            int slots = sz >= 4 ? 4 : 2;
            int low = top - slots + 1;
            int baseNum = slots == 4 && top == 25 && !cAbi ? 24 : low;
            // Argument registers must be R16..R25: loading an immediate (LDI/SUBI/...) requires a
            // high register, and arg values include constants. Assigning a base below R16 (which
            // avr-gcc reaches for many args) makes the assembler reject "register above 15 required".
            // Reject rather than silently miscompile (the old code capped at 4 and dropped the rest).
            if (baseNum < 16)
                throw new Exception(
                    "too many/wide arguments to pass in registers (they must fit R16..R25); " +
                    "use fewer parameters, pack them into a struct/array, or mark the function @inline");
            bases.Add("R" + baseNum);
            top = low - 1;
        }

        return bases;
    }

    // An argument's home: either a register (R16..R25) or a byte offset into the fixed SRAM
    // overflow region `_arg_spill`. Register args use the same R16..R25 assignment as ArgBaseRegs;
    // once an argument no longer fits there, it and every later argument spill to SRAM. Spilling
    // (rather than reaching into R8..R15) preserves the register allocator's invariant that the
    // R2..R15 home pool is never touched by the calling convention, so live variables survive calls.
    private readonly record struct ArgLoc(bool IsReg, string Reg, int SpillOffset, int Size);

    // tagIndexes (RFC 0009 section 10): the argument indexes that carry a union member
    // tag byte. A tag sits immediately after its payload in the argument run. When the
    // payload is a 1-byte register argument the tag rides the payload's own slot -- the
    // slot reserves two registers but a 1-byte payload only occupies the low one, so the
    // tag loads into the high byte and costs no extra register pair. A wider payload
    // fills its slot, so the tag takes the next slot (or spill byte) like an ordinary arg.
    private static List<ArgLoc> AssignArgLocations(IReadOnlyList<int> sizes, out int spillBytes,
                                                  bool cAbi = false, IReadOnlySet<int>? tagIndexes = null)
    {
        var locs = new List<ArgLoc>(sizes.Count);
        int top = 25;
        int spill = 0;
        bool spilling = false;
        for (int argIdx = 0; argIdx < sizes.Count; argIdx++)
        {
            int sz = sizes[argIdx];
            if (tagIndexes != null && tagIndexes.Contains(argIdx) && sz == 1
                && locs.Count > 0 && locs[^1].IsReg && locs[^1].Size == 1)
            {
                // Shared slot: the tag is the payload slot's high byte.
                int payloadBase = int.Parse(locs[^1].Reg[1..]);
                locs.Add(new ArgLoc(true, "R" + (payloadBase + 1), 0, 1));
                continue;
            }
            int slots = sz >= 4 ? 4 : 2;
            if (!spilling)
            {
                int low = top - slots + 1;
                int baseNum = slots == 4 && top == 25 && !cAbi ? 24 : low;
                if (baseNum >= 16)
                {
                    locs.Add(new ArgLoc(true, "R" + baseNum, 0, sz));
                    top = low - 1;
                    continue;
                }
                spilling = true;   // out of R16..R25 — this and all later args go to SRAM
            }
            // A spilled arg wider than 2 bytes would need 4 scratch registers to stage through;
            // that is not worth the complexity for an over-budget wide argument. Reject clearly.
            if (sz > 2)
                throw new Exception(
                    "too many arguments: an argument wider than 2 bytes overflows the register file; " +
                    "reorder so wide arguments come first, use fewer parameters, or mark it @inline");
            locs.Add(new ArgLoc(false, "", spill, sz));
            spill += sz;
        }
        spillBytes = spill;
        return locs;
    }

    // Stage a spilled argument through R26:R27 (X — call-clobbered, never an arg or home register)
    // and store it to the SRAM overflow region. Spilled args are <= 2 bytes (see AssignArgLocations).
    private void StoreArgToSpill(Val arg, int offset, DataType type)
    {
        int sz = type.SizeOf();
        LoadIntoReg(arg, "R26", type);
        Emit("STS", $"_arg_spill + {offset}", "R26");
        if (sz >= 2) Emit("STS", $"_arg_spill + {offset + 1}", "R27");
    }

    // Fill the high bytes [srcSize..size-1] of a widened value once its real low bytes are loaded.
    // zeroExt clears them; signExt replicates the sign of the source's highest real byte (the SBC
    // idiom yields 0xFF when negative, 0x00 otherwise). Covers all widths: int8->int16/int32 and
    // int16->int32 (the latter two were previously left as garbage — only size==2 was handled).
    private void EmitWidenFill(bool signExt, bool zeroExt, int srcSize, int size,
                               string reg, string regH, string regB2, string regB3)
    {
        if (zeroExt)
        {
            if (size >= 2 && srcSize < 2) Emit("CLR", regH);
            if (size == 4 && srcSize < 4) { Emit("CLR", regB2); Emit("CLR", regB3); }
            return;
        }
        if (!signExt) return;

        if (srcSize >= 2)
        {
            // srcSize==2 -> size==4: sign-fill bytes 2,3 from the real high byte (regH).
            Emit("MOV", regB2, regH);
            Emit("LSL", regB2);
            Emit("SBC", regB2, regB2);
            Emit("MOV", regB3, regB2);
        }
        else
        {
            // srcSize==1: sign-fill byte1 (and bytes 2,3 when widening to 32-bit) from reg.
            Emit("MOV", regH, reg);
            Emit("LSL", regH);
            Emit("SBC", regH, regH);
            if (size == 4) { Emit("MOV", regB2, regH); Emit("MOV", regB3, regH); }
        }
    }

    private void LoadIntoReg(Val val, string reg, DataType type = DataType.UINT8)
    {
        int size = type.SizeOf();
        var regH  = size >= 2 ? GetHighReg(reg) : "";
        // For 32-bit: byte2=R22, byte3=R23 (AVR-GCC uint32 convention when base=R24)
        // When base is not R24, fall back to reg+2/+3 (not used for 32-bit in practice)
        var regB2 = size == 4 ? (reg == "R24" ? "R22" : $"R{int.Parse(reg[1..]) + 2}") : "";
        var regB3 = size == 4 ? (reg == "R24" ? "R23" : $"R{int.Parse(reg[1..]) + 3}") : "";

        switch (val)
        {
            case ArrayBase ab:
            {
                string regH2 = GetHighReg(reg);
                // Try the array base name first (registered via ArrayStore), then fall back
                // to the first element "__0" (registered via individual Copy instructions).
                int abOffset;
                bool found = _stackLayout.TryGetValue(ab.ArrayName, out abOffset)
                          || _stackLayout.TryGetValue(ab.ArrayName + "__0", out abOffset);
                if (found) {
                    int absAddr = RamStart() + abOffset;
                    Emit("LDI", reg,   $"lo8(0x{absAddr:X4})");
                    Emit("LDI", regH2, $"hi8(0x{absAddr:X4})");
                } else {
                    string label = AsmSymbol(ab.ArrayName);
                    Emit("LDI", reg,   $"lo8({label})");
                    Emit("LDI", regH2, $"hi8({label})");
                }
                return;
            }
            case Constant c:
            {
                Emit("LDI", reg, $"{c.Value & 0xFF}");
                if (size >= 2) Emit("LDI", regH, $"{(c.Value >> 8) & 0xFF}");
                if (size == 4) { Emit("LDI", regB2, $"{(c.Value >> 16) & 0xFF}"); Emit("LDI", regB3, $"{(c.Value >> 24) & 0xFF}"); }
                return;
            }
            case FunctionRef fr:
            {
                // Load function word address (gs() modifier) into register pair.
                Emit("LDI", reg, $"lo8(gs({fr.FunctionName}))");
                if (size >= 2) Emit("LDI", regH, $"hi8(gs({fr.FunctionName}))");
                return;
            }
            case FlashStrAddr fs:
            {
                // 16-bit flash BYTE address of an interned string (FlashData label is
                // "__flash_" + name, same convention as ArrayLoadFlash). Loaded byte-wise
                // via LPM by FlashLoadPtr, so this is a byte address (no gs()/word scaling).
                string fsLabel = "__flash_" + fs.Name.Replace('.', '_');
                Emit("LDI", reg, $"lo8({fsLabel})");
                if (size >= 2) Emit("LDI", regH, $"hi8({fsLabel})");
                return;
            }
            case MemoryAddress mem:
            {
                // A register operand carries its OWN width, and `size` is the width the
                // DESTINATION wants. Reading `size` bytes from the address made an 8-bit
                // register in a 16-bit context load the register ONE BYTE ABOVE as its high
                // half: `d: uint16 = GPIOR1.value` emitted `IN R24, 0x2A` then
                // `LDS R25, 0x004B`, so d came back with GPIOR2 in the top byte, and the
                // same shape on GPIOR0 read SREG. Load the source's real bytes and widen,
                // which is what every other source kind in this method already does.
                // A genuinely 16-bit register (TCNT1 as ptr[uint16]) has SizeOf() == 2 and
                // still loads both bytes.
                DataType memType = GetValType(val);
                int memSize = memType.SizeOf();
                bool memSignExt = size > memSize && IsSignedType(memType);
                bool memZeroExt = size > memSize && !IsSignedType(memType);

                if (mem.Address is >= 0x20 and <= 0x5F)
                    Emit("IN", reg, $"0x{mem.Address - 0x20:X2}");
                else
                    Emit("LDS", reg, $"0x{mem.Address:X4}");
                if (size >= 2 && memSize >= 2) Emit("LDS", regH,  $"0x{mem.Address + 1:X4}");
                if (size == 4 && memSize >= 4) { Emit("LDS", regB2, $"0x{mem.Address + 2:X4}"); Emit("LDS", regB3, $"0x{mem.Address + 3:X4}"); }
                EmitWidenFill(memSignExt, memZeroExt, memSize, size, reg, regH, regB2, regB3);
                return;
            }
        }

        var name = val switch { Variable v2 => v2.Name, Temporary t2 => t2.Name, _ => "" };

        // "__exn_r22_capture" is a register alias: it represents R22 at catch-dispatcher
        // entry — the physical register where SignalError deposited the error code.
        // Compiled as MOV reg, R22 (zero SRAM cost, no stack-overlay risk).
        if (name == "__exn_r22_capture")
        {
            if (reg != "R22") Emit("MOV", reg, "R22");
            return;
        }

        if (!string.IsNullOrEmpty(name) && _regLayout.TryGetValue(name, out var srcReg))
        {
            DataType sourceType = GetValType(val);
            int srcSize = sourceType.SizeOf();
            bool signExt = size > srcSize && IsSignedType(sourceType);
            bool zeroExt = size > srcSize && !IsSignedType(sourceType);
            int srcN = int.Parse(srcReg[1..]);

            if (srcReg != reg) Emit("MOV", reg, srcReg);
            // Load the source's real bytes that the target needs (the rest are filled below).
            if (size >= 2 && srcSize >= 2) Emit("MOV", regH, GetHighReg(srcReg));
            if (size == 4 && srcSize >= 4) { Emit("MOV", regB2, $"R{srcN + 2}"); Emit("MOV", regB3, $"R{srcN + 3}"); }
            EmitWidenFill(signExt, zeroExt, srcSize, size, reg, regH, regB2, regB3);
            return;
        }

        if (!string.IsNullOrEmpty(name) && _tmpRegLayout.TryGetValue(name, out var tmpReg))
        {
            DataType sourceType = GetValType(val);
            int srcSize = sourceType.SizeOf();
            bool signExt = size > srcSize && IsSignedType(sourceType);
            bool zeroExt = size > srcSize && !IsSignedType(sourceType);
            int tmpN = int.Parse(tmpReg[1..]);

            if (tmpReg != reg) Emit("MOV", reg, tmpReg);
            if (size >= 2 && srcSize >= 2) Emit("MOV", regH, GetHighReg(tmpReg));
            if (size == 4 && srcSize >= 4) { Emit("MOV", regB2, $"R{tmpN + 2}"); Emit("MOV", regB3, $"R{tmpN + 3}"); }
            EmitWidenFill(signExt, zeroExt, srcSize, size, reg, regH, regB2, regB3);
            return;
        }

        if (!string.IsNullOrEmpty(name) && _stackLayout.TryGetValue(name, out int offset))
        {
            bool nearY = offset + (size - 1) < 64;
            DataType sourceType = GetValType(val);
            int srcSize = sourceType.SizeOf();
            bool signExt = size > srcSize && IsSignedType(sourceType);
            bool zeroExt = size > srcSize && !IsSignedType(sourceType);

            if (nearY)
            {
                EmitSlotLoad(reg, offset);
                if (size >= 2 && srcSize >= 2) EmitSlotLoad(regH, offset + 1);
                if (size == 4 && srcSize >= 4) { EmitSlotLoad(regB2, offset + 2); EmitSlotLoad(regB3, offset + 3); }
            }
            else
            {
                var abs = RamStart() + offset;
                Emit("LDS", reg, $"0x{abs:X4}");
                if (size >= 2 && srcSize >= 2) Emit("LDS", regH, $"0x{abs + 1:X4}");
                if (size == 4 && srcSize >= 4) { Emit("LDS", regB2, $"0x{abs + 2:X4}"); Emit("LDS", regB3, $"0x{abs + 3:X4}"); }
            }
            EmitWidenFill(signExt, zeroExt, srcSize, size, reg, regH, regB2, regB3);
            return;
        }

        var addr = ResolveAddress(val);
        if (string.IsNullOrEmpty(addr)) return;
        DataType srcType = GetValType(val);
        int srcSizeA = srcType.SizeOf();
        bool signExtA = size > srcSizeA && IsSignedType(srcType);
        bool zeroExtA = size > srcSizeA && !IsSignedType(srcType);

        Emit("LDS", reg, addr);
        if (size >= 2 && srcSizeA >= 2) Emit("LDS", regH, addr + "+1");
        if (size == 4 && srcSizeA >= 4) { Emit("LDS", regB2, addr + "+2"); Emit("LDS", regB3, addr + "+3"); }
        EmitWidenFill(signExtA, zeroExtA, srcSizeA, size, reg, regH, regB2, regB3);
    }

    private void StoreRegInto(string reg, Val val, DataType type = DataType.UINT8)
    {
        if (val is Constant) return;
        int size = type.SizeOf();
        var regH  = size >= 2 ? GetHighReg(reg) : "";
        var regB2 = size == 4 ? (reg == "R24" ? "R22" : $"R{int.Parse(reg[1..]) + 2}") : "";
        var regB3 = size == 4 ? (reg == "R24" ? "R23" : $"R{int.Parse(reg[1..]) + 3}") : "";

        if (val is MemoryAddress mem)
        {
            // A 16-bit peripheral register pair is committed by the write of its LOW byte,
            // which takes the high half from the shared TEMP latch, so the high byte must be
            // stored FIRST. Storing low first committed the pair with a stale TEMP and then
            // only refilled TEMP with the real high byte: `TCNT1.value = v` landed as
            // (stale << 8) | lo. Reads keep the other order, low first, because reading the
            // low byte is what latches the high one.
            if (size >= 2)
            {
                if (size == 4) { Emit("STS", $"0x{mem.Address + 3:X4}", regB3); Emit("STS", $"0x{mem.Address + 2:X4}", regB2); }
                Emit("STS", $"0x{mem.Address + 1:X4}", regH);
            }
            if (mem.Address is >= 0x20 and <= 0x5F)
                Emit("OUT", $"0x{mem.Address - 0x20:X2}", reg);
            else
                Emit("STS", $"0x{mem.Address:X4}", reg);
            return;
        }

        var name = val switch { Variable v => v.Name, Temporary t => t.Name, _ => "" };

        if (!string.IsNullOrEmpty(name) && _regLayout.TryGetValue(name, out var dstReg))
        {
            if (dstReg != reg) Emit("MOV", dstReg, reg);
            if (size >= 2) Emit("MOV", GetHighReg(dstReg), regH);
            if (size == 4) { Emit("MOV", $"R{int.Parse(dstReg[1..]) + 2}", regB2); Emit("MOV", $"R{int.Parse(dstReg[1..]) + 3}", regB3); }
            return;
        }

        if (!string.IsNullOrEmpty(name) && _tmpRegLayout.TryGetValue(name, out var tmpReg))
        {
            if (tmpReg != reg) Emit("MOV", tmpReg, reg);
            if (size >= 2) Emit("MOV", GetHighReg(tmpReg), regH);
            if (size == 4) { Emit("MOV", $"R{int.Parse(tmpReg[1..]) + 2}", regB2); Emit("MOV", $"R{int.Parse(tmpReg[1..]) + 3}", regB3); }
            return;
        }

        if (!string.IsNullOrEmpty(name) && _stackLayout.TryGetValue(name, out int offset))
        {
            bool nearY = offset + (size - 1) < 64;
            if (nearY)
            {
                EmitSlotStore(offset, reg);
                if (size >= 2) EmitSlotStore(offset + 1, regH);
                if (size == 4) { EmitSlotStore(offset + 2, regB2); EmitSlotStore(offset + 3, regB3); }
            }
            else
            {
                var abs = RamStart() + offset;
                Emit("STS", $"0x{abs:X4}", reg);
                if (size >= 2) Emit("STS", $"0x{abs + 1:X4}", regH);
                if (size == 4) { Emit("STS", $"0x{abs + 2:X4}", regB2); Emit("STS", $"0x{abs + 3:X4}", regB3); }
            }
            return;
        }

        var addr = ResolveAddress(val);
        if (string.IsNullOrEmpty(addr)) return;
        Emit("STS", addr, reg);
        if (size >= 2) Emit("STS", addr + "+1", regH);
        if (size == 4) { Emit("STS", addr + "+2", regB2); Emit("STS", addr + "+3", regB3); }
    }

    // Zero a destination through the ABI's hardwired-zero R1 (kept CLR'd since the
    // prologue) instead of loading 0 into a register pair first: a 16-bit slot store
    // costs 2 instructions instead of LDI+LDI+STD+STD.
    private void StoreZeroInto(Val val, DataType type)
    {
        int size = type.SizeOf();
        if (val is MemoryAddress mem)
        {
            // High byte first, like StoreRegInto: the LOW byte's write is what commits a
            // TEMP-latched 16-bit register pair, so it goes last even when every byte is zero.
            for (int i = size - 1; i >= 1; i--)
                Emit("STS", $"0x{mem.Address + i:X4}", "R1");
            if (mem.Address is >= 0x20 and <= 0x5F)
                Emit("OUT", $"0x{mem.Address - 0x20:X2}", "R1");
            else
                Emit("STS", $"0x{mem.Address:X4}", "R1");
            return;
        }

        var name = val switch { Variable v => v.Name, Temporary t => t.Name, _ => "" };

        if (!string.IsNullOrEmpty(name) && _regLayout.TryGetValue(name, out var dstReg))
        {
            Emit("CLR", dstReg);
            if (size >= 2) Emit("CLR", GetHighReg(dstReg));
            if (size == 4) { Emit("CLR", $"R{int.Parse(dstReg[1..]) + 2}"); Emit("CLR", $"R{int.Parse(dstReg[1..]) + 3}"); }
            return;
        }

        if (!string.IsNullOrEmpty(name) && _tmpRegLayout.TryGetValue(name, out var tmpReg))
        {
            Emit("CLR", tmpReg);
            if (size >= 2) Emit("CLR", GetHighReg(tmpReg));
            if (size == 4) { Emit("CLR", $"R{int.Parse(tmpReg[1..]) + 2}"); Emit("CLR", $"R{int.Parse(tmpReg[1..]) + 3}"); }
            return;
        }

        if (!string.IsNullOrEmpty(name) && _stackLayout.TryGetValue(name, out int offset))
        {
            for (int i = 0; i < size; i++)
                EmitSlotStore(offset + i, "R1");
            return;
        }

        var zaddr = ResolveAddress(val);
        if (string.IsNullOrEmpty(zaddr)) return;
        Emit("STS", zaddr, "R1");
        for (int i = 1; i < size; i++)
            Emit("STS", zaddr + $"+{i}", "R1");
    }

    public override void Compile(ProgramIR program, TextWriter output)
    {
        // First thing, before any pass can ask for a size: a .mir from a compiler that
        // predates the geometry contract is refused here rather than compiled against
        // zeros. That silence is the defect this contract exists to end.
        _geometry = program.RequireDevice();

        _assembly.Clear();
        _flashArrayPool.Clear();
        _flashArraySizes.Clear();
        _allTmpRegNames.Clear();
        _labelCounter = 0;

        // Promote ISR-shared single-byte globals to GPIORn before any allocation
        // pass runs: promoted names become MemoryAddress operands, so the stack
        // and register allocators never see them and BSS shrinks accordingly.
        var gpiorPromotions = AvrGpiorPromotion.Apply(program, cfg);

        // An array whose storage outlives the frame that made it -- an instance
        // field array, or one whose address is stored into a global -- has object
        // lifetime, not call lifetime. Promote it to the global region before the
        // allocator runs, or a sibling call subtree's locals overlay its bytes.
        AvrEscapingArrays.Apply(program);

        var allocator = new StackAllocator();
        var (offsets, maxStack) = allocator.Allocate(program);
        _stackLayout = offsets;

        // The allocator lays out locals along IR-visible call edges only.
        // __pymcu_exn_tail is entered solely from the raw asm EmitExnRuntime emits --
        // no Call instruction ever names it -- so the walk never reaches it and its
        // whole subtree (the message printer, the UART string writer) gets no slots,
        // leaving the LDS/STS operands in their emitted bodies with no .equ to link
        // against. Walk that subtree here and give every missed local a fresh slot
        // above the high-water mark: the tail runs with all frames dead, on the way
        // to halt, so disjoint space is all it needs. A function's locals are the
        // Variable/Temporary operands in its body (inline-expanded ones carry an
        // "inline<N>_" prefix, not the function's), so the body is scanned, the same
        // shapes StackAllocator.BuildGraph registers.
        if (program.Functions.Any(f => f.Name == "__pymcu_exn_tail"))
        {
            var exnGlobalNames = new HashSet<string>(
                program.Globals.Select(g => g.Name), StringComparer.Ordinal);
            foreach (var ga in program.GlobalArrays.Keys) exnGlobalNames.Add(ga);

            var missed = new HashSet<string>(StringComparer.Ordinal);
            void CollectLocal(Val? v)
            {
                var name = v switch
                {
                    Variable vv => vv.Name,
                    Temporary tt => tt.Name,
                    _ => null,
                };
                if (name != null && !exnGlobalNames.Contains(name))
                    missed.Add(name);
            }

            var tailWorklist = new Queue<string>();
            var tailSeen = new HashSet<string>(StringComparer.Ordinal);
            tailWorklist.Enqueue("__pymcu_exn_tail");
            while (tailWorklist.Count > 0)
            {
                var tailFn = tailWorklist.Dequeue();
                if (!tailSeen.Add(tailFn)) continue;
                var tailFunc = program.Functions.FirstOrDefault(f => f.Name == tailFn);
                if (tailFunc == null) continue;
                foreach (var param in tailFunc.Params) missed.Add(param);
                foreach (var instr in tailFunc.Body)
                {
                    switch (instr)
                    {
                        case Copy c: CollectLocal(c.Src); CollectLocal(c.Dst); break;
                        case Bitcast bc: CollectLocal(bc.Src); CollectLocal(bc.Dst); break;
                        case Binary b: CollectLocal(b.Src1); CollectLocal(b.Src2); CollectLocal(b.Dst); break;
                        case Unary u: CollectLocal(u.Src); CollectLocal(u.Dst); break;
                        case BitSet bs: CollectLocal(bs.Target); break;
                        case BitClear bc: CollectLocal(bc.Target); break;
                        case BitCheck bck: CollectLocal(bck.Source); CollectLocal(bck.Dst); break;
                        case BitWrite bw: CollectLocal(bw.Target); CollectLocal(bw.Src); break;
                        case Call cl:
                            tailWorklist.Enqueue(cl.FunctionName);
                            CollectLocal(cl.Dst);
                            foreach (var ca in cl.Args) CollectLocal(ca);
                            break;
                        case Return r: CollectLocal(r.Value); break;
                        case JumpIfZero jz: CollectLocal(jz.Condition); break;
                        case JumpIfNotZero jnz: CollectLocal(jnz.Condition); break;
                        case JumpIfBitSet jbs: CollectLocal(jbs.Source); break;
                        case JumpIfBitClear jbc: CollectLocal(jbc.Source); break;
                        case JumpIfEqual je: CollectLocal(je.Src1); CollectLocal(je.Src2); break;
                        case JumpIfNotEqual jne: CollectLocal(jne.Src1); CollectLocal(jne.Src2); break;
                        case JumpIfLessThan jlt: CollectLocal(jlt.Src1); CollectLocal(jlt.Src2); break;
                        case JumpIfLessOrEqual jle: CollectLocal(jle.Src1); CollectLocal(jle.Src2); break;
                        case JumpIfGreaterThan jgt: CollectLocal(jgt.Src1); CollectLocal(jgt.Src2); break;
                        case JumpIfGreaterOrEqual jge: CollectLocal(jge.Src1); CollectLocal(jge.Src2); break;
                        case ArrayLoad al:
                            if (!exnGlobalNames.Contains(al.ArrayName)) missed.Add(al.ArrayName);
                            CollectLocal(al.Index); CollectLocal(al.Dst); break;
                        case ArrayLoadFlash alf: CollectLocal(alf.Index); CollectLocal(alf.Dst); break;
                        case ArrayStore ast:
                            if (!exnGlobalNames.Contains(ast.ArrayName)) missed.Add(ast.ArrayName);
                            CollectLocal(ast.Index); CollectLocal(ast.Src); break;
                        case IndirectCall ic:
                            CollectLocal(ic.FuncAddr);
                            foreach (var icArg in ic.Args) CollectLocal(icArg);
                            CollectLocal(ic.Dst);
                            break;
                        case LoadIndirect li: CollectLocal(li.SrcPtr); CollectLocal(li.Dst); break;
                        case StoreIndirect si: CollectLocal(si.Src); CollectLocal(si.DstPtr); break;
                        case AugAssign aa: CollectLocal(aa.Target); CollectLocal(aa.Operand); break;
                        case GcAlloc ga: CollectLocal(ga.Size); CollectLocal(ga.Dst); break;
                        case GcRoot gr: CollectLocal(gr.Var); break;
                        case GcUnroot gu: CollectLocal(gu.Var); break;
                        case FlashLoadPtr flp: CollectLocal(flp.Ptr); CollectLocal(flp.Index); CollectLocal(flp.Dst); break;
                        case BytearrayLoad bl:
                            if (!exnGlobalNames.Contains(bl.PtrName)) missed.Add(bl.PtrName);
                            CollectLocal(bl.Index); CollectLocal(bl.Dst); break;
                        case BytearrayStore bs:
                            if (!exnGlobalNames.Contains(bs.PtrName)) missed.Add(bs.PtrName);
                            CollectLocal(bs.Index); CollectLocal(bs.Src); break;
                        case SignalError se: CollectLocal(se.Code); break;
                        case VirtualCall vc:
                            CollectLocal(vc.Self);
                            CollectLocal(vc.Dst);
                            foreach (var va in vc.Args) CollectLocal(va);
                            break;
                        case InlineAsm ia:
                            if (ia.Operands != null)
                                foreach (var op in ia.Operands) CollectLocal(op);
                            break;
                    }
                }
            }

            foreach (var vname in missed)
            {
                if (_stackLayout.ContainsKey(vname)) continue;
                _stackLayout[vname] = maxStack;
                maxStack += Math.Max(1, allocator.VariableSizes.GetValueOrDefault(vname, 1));
            }
        }
        _maxStaticUsage = maxStack;
        // Static SRAM lives as .equ offsets from _stack_base, invisible to the
        // linker's MEMORY regions, so this is the only place overflow can be
        // caught. The hardware call stack grows down from RAMEND into the same
        // space, so the check has to leave room for it.
        //
        // The reservation used to be a flat 64 bytes. On the ATtiny13 and 13a that is the
        // ENTIRE SRAM, so the check reserved the whole chip and no program with any static
        // data compiled at all: a program needing 4 bytes was refused on a part with 64.
        // Half the chip is a defensible split on the smallest parts and leaves real room --
        // a call frame on a 2-byte-PC part is 2 bytes, so 32 bytes is a dozen frames deep --
        // while every AVR part with 128 bytes or more keeps the exact 64 it had, because
        // half of 128 is already 64. Only the two 64-byte parts see any change.
        //
        // A reservation derived from the actual call depth would be better still, and this
        // is deliberately not that: IndirectCall and VirtualCall make the depth unknowable
        // for any program that uses a callback or a vtable, and the registers an ISR
        // prologue pushes are not cheaply bounded. Guessing low there would trade a refusal
        // that is merely wrong for a stack that silently grows into the data.
        int sramAvailable = RamEnd() - RamStart() + 1;
        int stackReserve = Math.Min(64, sramAvailable / 2);
        if (maxStack + stackReserve > sramAvailable)
            throw new InvalidOperationException(
                $"static data needs {maxStack} bytes but {LayoutChip()} has {sramAvailable} bytes of SRAM " +
                $"(and the call stack needs {stackReserve} of them). Reduce array sizes or pick a chip with more RAM.");
        _needsGc = program.NeedsGc;
        _usesRefPayloads = program.UsesRefPayloads;
        _gcRefGlobals = program.Globals.Where(g => g.Type == DataType.GC_REF)
                                     .Select(g => g.Name).ToList();
        _needsHalt = false;
        _varSizes = allocator.VariableSizes;
        // RFC 0013 (docs/rfcs/0013-memory-model.md, PyMCU-rfc13), phase 0c
        // ("static by exclusion", team-lead directive 2026-09-30), section 2:
        // the startup clear loop (_bss_end, emitted below) has to cover every
        // byte of STATIC storage the program can read as zero-initialized.
        // Phase 0c decides "static" by exclusion, in StackAllocator itself
        // (RunAllocate's own pass, right after BuildGraph): AUTOMATIC is
        // exclusively a parameter, local or temporary declared of a function
        // (program.AutomaticLocals, the frontend's own binding bookkeeping,
        // plus every name ever seen as a compiler Temporary), so ANY other
        // name BuildGraph found needing a home -- most importantly a
        // flattened `self.field`/`obj.field` storage path, however many hops
        // separate it from a module-level root -- is given a home in this
        // same leading, never-recycled region instead of the per-function
        // frame-packing overlay, with no need to trace it back to a module-
        // level root (program.StaticFields' narrower test) or recognise a
        // compiler-minted token by its spelling (the retired
        // IsCompilerMintedStaticToken). allocator.StaticEnd already reflects
        // that decision (see StackAllocator.RunAllocate), so it is the bound
        // directly, with no supplementary scan here.
        //
        // An ordinary AUTOMATIC local is deliberately NOT covered: Python's
        // own rules already require a local be written before it is read
        // (section 3), so leaving those bytes uncovered is not a gap, it is
        // the zero-cost promise (section 6) -- a program with no static state
        // must not gain a clear loop it does not need.
        _bssSize = allocator.StaticEnd;
        _regLayout = AvrRegisterAllocator.Allocate(program, LoadProfileCounts(program));

        // Registers R2-R15 used as variable homes (including the high byte of a 16-bit home).
        //
        // The allocator hands these out uniquely per NAME, which is not uniquely per FUNCTION.
        // Two things break the "an ISR only touches its own homes" reading of that guarantee:
        // a function reachable from both an ISR and mainline code has ONE set of homes for both
        // invocations, and an @inline expanded in both is the SAME dotted name in both, so both
        // expansions are handed the SAME registers. Either way an ISR writes a register mainline
        // code is holding a live value in, and the prologue's fixed caller-saved set -- decided
        // before allocation ran -- does not cover R2-R15 (pymcu-avr#22).
        //
        // So every pool register in the program is pushed by an ISR prologue and TrimIsrContextSave
        // takes back the ones the handler's body provably never touches: exact after allocation,
        // and zero bytes for a body that stays in the caller-saved set.
        // Whether anything in this program can READ the T flag. Only BranchOnError compiles to a
        // BRTS, and SignalError is what sets T for one to read, so a program with neither cannot
        // observe what the soft-float runtime leaves there and needs no thunks (#384).
        _programReadsTFlag = program.Functions.Any(f =>
            f.Body.Any(i => i is BranchOnError or SignalError));
        _floatThunks.Clear();

        // A GLOBAL homed in the pool is the exception, and it must not be saved: the register IS
        // the variable's storage, shared by every function that names it, so pushing it on entry
        // and popping it on exit undoes the handler's write on RETI. That is PyMCU#328, where a
        // quadrature encoder counted every edge and reported 0 for ever. The allocator keeps
        // globals that an ISR SHARES with mainline code out of the pool for that reason; a global
        // only the handler names still reaches it, and pulseio's `_pulse_last` -- the timestamp
        // each edge leaves for the next one -- is one.
        var globalNames = new HashSet<string>(program.Globals.Select(g => g.Name), StringComparer.Ordinal);
        var homeRegs = new SortedSet<int>();
        _isrHomePartner.Clear();
        foreach (var (name, reg) in _regLayout)
        {
            int rn = ParseRegToken(reg);
            if (rn is < 2 or > 15) continue;
            bool sixteen = _varSizes.TryGetValue(name, out int sz) && sz == 2;
            if (globalNames.Contains(name)) continue;
            homeRegs.Add(rn);
            if (sixteen)
            {
                homeRegs.Add(rn + 1);
                _isrHomePartner[rn] = rn + 1;
                _isrHomePartner[rn + 1] = rn;
            }
        }
        _isrHomeRegs = homeRegs.Select(rn => "R" + rn).ToList();

        // RFC 0013 (docs/rfcs/0013-memory-model.md, PyMCU-rfc13), section 4: a
        // register needs the boot-time zero-initialisation guarantee only when it
        // homes an object of STATIC duration -- one whose value must survive from
        // before any user code runs, because it is read before this program's own
        // code would ever write it (a module global, or a field of an instance
        // built at module level, such as busio.I2C's self._locked backing
        // try_lock()/unlock()). The R2-R15 pool is also how this backend keeps an
        // ordinary AUTOMATIC local in a register instead of a stack slot: the
        // allocator hands out physical registers per NAME, and Python's own rule
        // already requires a local be written before it is read (RFC 0013 section
        // 3), so an automatic slot is safe by construction and never needs this.
        //
        // Unlike homeRegs above (which exists only to decide what an ISR prologue
        // must push, and deliberately SKIPS globals: a register-homed global must
        // not be saved/restored there, or the handler's own write gets undone on
        // RETI), this set answers "does this register need a defined value before
        // anything can read it" -- a global homed in a register needs that
        // guarantee exactly as much as a static instance field does, so globals
        // are INCLUDED here, not skipped.
        //
        // RFC 0013 phase 0c ("static by exclusion", team-lead directive
        // 2026-09-30): a register home is static -- needs the boot-time EOR --
        // whenever its name is NOT one the allocator recognised as AUTOMATIC
        // (allocator.AutomaticNames: every function's own parameter, local or
        // temporary, including @inline expansion locals under their expansion
        // prefix -- see StackAllocator.RunAllocate and AutomaticNames' own doc
        // comment). This replaces the earlier globalNames-union-StaticFields
        // test: a flattened `self.field`/`obj.field` storage path is never a
        // function's own parameter/local/temporary, so it falls out of
        // AutomaticNames automatically, with no need to trace it back to a
        // module-level root (StaticFields' own test) or recognise a compiler-
        // minted token by its spelling (the retired IsCompilerMintedStaticToken)
        // -- and unlike "name used in more than one function" (deliberately
        // never used here: it mis-sized the DSE protection this RFC's phase 0
        // keeps out of Optimizer.cs, see PyMCU-dse's reverted framebuf
        // regression, and would misclassify a parameter shared by inlining),
        // AutomaticNames answers per NAME's own binding role, not by counting
        // how many functions mention it.
        var staticNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, _) in _regLayout)
            if (!allocator.AutomaticNames.Contains(name))
                staticNames.Add(name);

        var allPoolRegs = new SortedSet<int>();
        foreach (var (name, reg) in _regLayout)
        {
            int rn = ParseRegToken(reg);
            if (rn is < 2 or > 15) continue;
            if (!staticNames.Contains(name)) continue;
            allPoolRegs.Add(rn);
            if (_varSizes.TryGetValue(name, out int sz2) && sz2 == 2)
                allPoolRegs.Add(rn + 1);
        }
        _allPoolHomeRegs = allPoolRegs.Select(rn => "R" + rn).ToList();

        // Build set of float-typed variable names for correct register assignment.
        _varIsFloat = [];
        foreach (var func in program.Functions)
            foreach (var instr in func.Body)
            {
                // EVERY Val the instruction touches, from the one exhaustive walker in this
                // backend. This set decides the register layout a float is spilled with, and it
                // used to be a hand-written list of a dozen kinds. A float whose every use was a
                // kind the list did not name was spilled with the R24-anchored uint32 layout and
                // then read back by the float path with the R22-anchored C layout: the two 16-bit
                // halves swap.
                //
                // That was closed once for COMPARISONS, because `def gt(t: float, k: float):
                // return t > k` answered false for every pair of values while the same comparison
                // one float add later answered correctly, the add having rewritten the slot
                // (PyMCU#388). It stayed open for every other kind: `-t` on a float parameter
                // answered -0.0 for every value, measured on atmega328p. Closing it by asking the
                // walker closes the class instead of a second dozen cases.
                AvrGpiorPromotion.VisitVals(instr, v =>
                {
                    if (v is Variable vv && vv.Type == DataType.FLOAT) _varIsFloat.Add(vv.Name);
                    if (v is Temporary tt && tt.Type == DataType.FLOAT) _varIsFloat.Add(tt.Name);
                });
            }

        // Build function parameter size map for correct call-site arg loading.
        _functionParamSizes.Clear();
        _functionTagParams.Clear();
        _functionReturnTypes.Clear();
        foreach (var func in program.Functions)
        {
            var sizes = new List<int>();
            foreach (var p in func.Params)
                sizes.Add(_varSizes.TryGetValue(p, out int sz) ? sz : 1);
            _functionParamSizes[func.Name] = sizes;
            _functionTagParams[func.Name] = func.TagParams != null
                ? new HashSet<int>(func.TagParams) : null;
            _functionReturnTypes[func.Name] = func.ReturnType;
        }

        // @extern functions have no body, so they never appear in program.Functions. Their
        // declared widths arrive alongside the symbol list instead; without them a call site
        // sized each argument by the width of the VALUE, and arduino_map(0, 1023, 255) loaded
        // R24 while leaving R25 -- the high half of a uint16_t parameter -- undefined.
        foreach (var sig in program.ExternSignatures)
            _functionParamSizes[sig.Symbol] = sig.ParamTypes.Select(t => t.SizeOf()).ToList();

        _externSymbols.Clear();
        foreach (var sym in program.ExternSymbols)
            _externSymbols.Add(sym);

        // A parameter that never appears as a Variable in the body -- unused, or reached
        // only through instruction kinds StackAllocator does not register -- has no entry
        // in _varSizes, and the IR carries no declared parameter types. The widest value
        // any call site actually passes is the only remaining bound. It matters for
        // layout, not for the parameter itself: an arg0 delivered as a float occupies
        // R22:R25 (or R24/R25/R22/R23 as a uint32) regardless of what argLocs[0] says, so
        // understating it lets the next argument's window overlap those registers and the
        // callee reads bytes the caller overwrote. Only parameters with no width of their
        // own are touched -- a declared width stays authoritative even when a call site
        // passes a wider temporary.
        var funcByName = new Dictionary<string, Function>();
        foreach (var func in program.Functions)
            funcByName[func.Name] = func;
        foreach (var caller in program.Functions)
            foreach (var instr in caller.Body)
            {
                if (instr is not Call cl) continue;
                if (_externSymbols.Contains(cl.FunctionName)) continue;
                if (!funcByName.TryGetValue(cl.FunctionName, out var callee)) continue;
                if (!_functionParamSizes.TryGetValue(cl.FunctionName, out var ps)) continue;
                for (var k = 0; k < cl.Args.Count && k < callee.Params.Count; k++)
                {
                    if (_varSizes.ContainsKey(callee.Params[k])) continue;
                    var w = GetValType(cl.Args[k]).SizeOf();
                    if (w > ps[k]) ps[k] = w;
                }
            }

        // Record how long each flash table is, before any function is compiled: a load of a
        // table larger than 256 bytes needs a 16-bit index, and the FlashData instruction that
        // carries the table may be compiled after the function that reads it.
        foreach (var func in program.Functions)
            foreach (var instr in func.Body)
                if (instr is FlashData fdSize)
                    _flashArraySizes[fdSize.Name] = fdSize.Bytes.Count;

        // Size the SRAM overflow region: the most bytes any direct call passes beyond R16..R25.
        _argSpillBytes = 0;
        foreach (var func in program.Functions)
            foreach (var instr in func.Body)
            {
                if (instr is not Call cl) continue;
                var sizes = _functionParamSizes.TryGetValue(cl.FunctionName, out var ps) && ps.Count >= cl.Args.Count
                    ? ps
                    : cl.Args.Select(a => GetValType(a).SizeOf()).ToList();
                try
                {
                    AssignArgLocations(sizes.Take(cl.Args.Count).ToList(), out int sb,
                        tagIndexes: _functionTagParams.GetValueOrDefault(cl.FunctionName));
                    if (sb > _argSpillBytes) _argSpillBytes = sb;
                }
                catch { /* over-budget call; the per-call emit reports it with the right diagnostic */ }
            }

        EmitComment("Generated by pymcuc for " + cfg.Chip);

        foreach (var (gName, gAddr) in gpiorPromotions.OrderBy(kv => kv.Value))
            EmitComment($"volatile '{gName}' -> GPIOR @ 0x{gAddr:X2} (ISR-shared, auto-promoted)");

        foreach (var sym in program.ExternSymbols)
            EmitRaw(".extern " + sym);
        if (program.ExternSymbols.Count > 0) EmitRaw("");

        EmitRaw($".equ RAMSTART, 0x{RamStart():X4}");
        EmitRaw(".equ _stack_base, RAMSTART");
        EmitRaw($".equ RAMEND, 0x{RamEnd():X4}");

        foreach (var (name, offset) in _stackLayout)
        {
            if (_regLayout.ContainsKey(name)) continue;
            if (_allTmpRegNames.Contains(name)) continue;
            var safeName = AsmSymbol(name);
            if (safeName.Length == 0) continue;
            EmitRaw($".equ {safeName}, _stack_base + {offset}");
        }

        if (_bssSize > 0)
            EmitRaw($".equ _bss_end, _stack_base + {_bssSize}");

        // Fixed SRAM region for arguments that overflow R16..R25, placed just above the static
        // frame (the hardware stack grows down from RAMEND, far above). A callee reads its spilled
        // args from here at entry, before any nested call, so a single shared region is safe.
        if (_argSpillBytes > 0)
            EmitRaw($".equ _arg_spill, _stack_base + {_maxStaticUsage}");

        if (program.NeedsGc)
            // Roots are pushed in function prologues and popped at returns, and the
            // language has no recursion, so the program's total GcRoot count bounds
            // the live shadow-stack depth -- plus the GC_REF globals seeded once at
            // gc_init, which never pop. Sizing the region to that total (instead of
            // the flat 64 slots) hands the slack back to the heap: adafruit_irremote's
            // decode_bits on a 65-pulse frame needs ~570 B live, which the flat
            // reserve left ~10 B short on an Uno.
            EmitGcSramLayout(Math.Clamp(
                (program.Functions.Sum(f => f.Body.Count(i => i is GcRoot)) +
                 program.Globals.Count(g => g.Type == DataType.GC_REF)) * 2, 2, 128));

        EmitRaw("");

        // ISR map
        var isrMap = new SortedDictionary<int, Function>();
        foreach (var func in program.Functions.Where(func => func.IsInterrupt))
        {
            // The vector is a byte address into the table emitted below (vec*2 for each
            // vector the chip has after reset: 0x02..0x32 on an ATmega328P, 0x02..0x54 on
            // an ATmega32U4). A vector outside that range — or
            // an odd one — would never match a table slot, so the handler was silently
            // dropped (it ran as dead code, the vector jumped to __bad_interrupt). Reject it.
            var lastVector = (Device().Vectors - 1) * 2;
            if (func.InterruptVector < 2 || func.InterruptVector > lastVector || (func.InterruptVector & 1) != 0)
            {
                throw new Exception(
                    $"@interrupt vector 0x{func.InterruptVector:X} on '{func.Name}' is out of range; " +
                    $"expected an even vector address in 0x02..0x{lastVector:X2} for {LayoutChip()} " +
                    "(twice the vector number in the chip's header)");
            }

            // Add duplicate ISR check that was missing in the C# port
            if (!isrMap.TryAdd(func.InterruptVector, func))
            {
                throw new Exception($"Multiple ISRs defined for vector 0x{func.InterruptVector:X4}");
            }
        }

        EmitRaw(".org 0x0000");
        EmitRaw(".global main");
        Emit("RJMP", "main");

        // Always emit the vector table. Unused vectors jump to __bad_interrupt which
        // performs a soft reset, matching avr-libc safety semantics.
        // AVR8Sharp sets cpu.Pc = overflowInterrupt (a byte address on real hardware,
        // e.g. 0x12 for Timer2 OVF). Since ProgramMemory is word-indexed, cpu.Pc=0x12
        // executes from byte 0x24 (= 2 × 0x12).
        // AVRA .org uses WORD addresses, and _avra_to_gnuas() multiplies by 2:
        //   AVRA .org 0x0012 → avr-as .org 0x0024 (byte).
        // To place RJMP at byte 0x0024, we need AVRA .org = 0x0012 = vec*2.
        // This matches overflowInterrupt = vec*2 (the byte address on real hardware).
        // Vector-table slot size depends on the core. Parts with JMP/CALL (avr5/avr6) use
        // 2-word (4-byte) slots — an RJMP placed every 2 words (AVRA word .org = vec*2).
        // Parts without them (avr4 ATmega48/88, avr25 ATtiny) have 1-word (2-byte) slots,
        // so the table is half as wide (.org = vec).
        // _avra_to_gnuas() doubles the word .org to a byte .org either way.
        var vecWordStride = HasJmpCall() ? 2 : 1;
        for (var vec = 1; vec < Device().Vectors; vec++)
        {
            EmitRaw($".org 0x{vec * vecWordStride:X4}");

            if (isrMap.TryGetValue(vec * 2, out var isrFunc))
            {
                Emit("RJMP", isrFunc.Name);
            }
            else
            {
                Emit("RJMP", "__bad_interrupt");
            }
        }

        EmitRaw("");
        EmitLabel("__bad_interrupt");
        Emit("RJMP", "main");
        EmitRaw("");

        // Emit flash-resident vtables for classes that still require virtual dispatch
        // after the devirtualization pass (empty for the vast majority of programs).
        EmitVtables(program);

        // --- Call Graph Analysis for DCE ---
        // Runs before any function is emitted: the const-delay census below needs the
        // surviving call sites, and an ISR can hold delay sites too.
        var referencedFuncs = new HashSet<string>();
        var worklist = new Queue<string>();

        void AddRef(string name)
        {
            if (referencedFuncs.Add(name))
                worklist.Enqueue(name);
        }

        // Collect the constant exception codes raised anywhere in the program so EmitExnRuntime
        // emits their diagnostic name table + UART printer. (Done over the whole program rather
        // than relying on per-function codegen, which DCE can skip.) Hoisted ahead of the
        // reference walk because the unhandled path's raw asm is what reaches
        // __pymcu_exn_tail, and only a function in the graph survives.
        foreach (var f in program.Functions)
            foreach (var se in f.Body.OfType<SignalError>())
                if (se.Code is Constant ce && ce.Value != 0)
                    _usedExnCodes.Add(ce.Value);

        // Emit the exception runtime when the T-flag model calls __pymcu_unhandled_exn
        // for an unmatched catch.
        bool needsExnRuntime = program.Functions.Any(f =>
                f.Body.OfType<Call>().Any(c => c.FunctionName == "__pymcu_unhandled_exn")
                || f.Body.OfType<BranchOnError>().Any(b => b.ErrorLabel == "__pymcu_unhandled_exn"));
        bool hasExnTail = program.Functions.Any(f => f.Name == "__pymcu_exn_tail");

        AddRef("main");
        foreach (var f in program.Functions.Where(f => f.IsInterrupt))
            AddRef(f.Name);
        foreach (var sym in program.ExternSymbols)
            AddRef(sym);
        // __pymcu_exn_tail is only ever called from the raw asm EmitExnRuntime writes
        // after the peephole pass -- the instruction walk cannot see it, so it is added
        // by name. The printer and writers it calls are reached through its body.
        if (needsExnRuntime && hasExnTail)
            AddRef("__pymcu_exn_tail");

        while (worklist.Count > 0)
        {
            var fName = worklist.Dequeue();
            var f = program.Functions.FirstOrDefault(x => x.Name == fName);
            if (f == null) continue;
            foreach (var instr in f.Body)
            {
                if (instr is Call c)
                {
                    // A constant delay lowers to a calibrated busy loop, so the
                    // _delay_*_avr subroutine itself is only needed for runtime counts.
                    if (ConstDelayLoops(c) is { }) continue;
                    AddRef(c.FunctionName);
                }
                // VirtualCall: the DefiningClass implementation must survive DCE.
                if (instr is VirtualCall vc2)
                    AddRef(vc2.DefiningClass + "_" + vc2.MethodName);
                var valsToCheck = instr switch
                {
                    Binary b => new[] { b.Src1, b.Src2, b.Dst },
                    Copy cp => new[] { cp.Src, cp.Dst },
                    Return r => r.Value != null ? new[] { r.Value } : Array.Empty<Val>(),
                    Call cl => [.. cl.Args, cl.Dst],
                    ArrayStore ast => new[] { ast.Src },
                    _ => Array.Empty<Val>()
                };
                foreach (var v in valsToCheck)
                {
                    if (v is FunctionRef fr) AddRef(fr.FunctionName);
                }
            }
        }
        // ------------------------------------

        // Only a function that is emitted can raise: a code seen solely in a function DCE drops
        // (a library helper nothing calls) would still cost its name string and its dispatch
        // entry in the unhandled-exception printer.
        _usedExnCodes.Clear();
        foreach (var func in program.Functions
                     .Where(f => referencedFuncs.Contains(f.Name) || f.IsInterrupt)
                     .Where(f => f.IsInterrupt || !f.IsInline || f.Name == "main"))
            foreach (var se in func.Body.OfType<SignalError>())
                if (se.Code is Constant ce && ce.Value != 0)
                    _usedExnCodes.Add(ce.Value);

        // Census of the constant-delay busy loops that will actually be emitted, keyed by
        // (count, width). A pair reached from enough sites becomes a shared subroutine
        // instead of an inline loop per site (see EmitConstDelay).
        _delaySiteCensus.Clear();
        _emittedDelaySubs.Clear();
        foreach (var func in program.Functions
                     .Where(f => referencedFuncs.Contains(f.Name))
                     .Where(f => f.IsInterrupt || !f.IsInline || f.Name == "main"))
            foreach (var instr in func.Body)
                if (instr is Call dc && ConstDelayLoops(dc) is { } dl)
                    _delaySiteCensus[dl] = _delaySiteCensus.GetValueOrDefault(dl) + 1;

        foreach (var func in program.Functions.Where(func => func.IsInterrupt))
            CompileFunction(func);

        foreach (var func in program.Functions.Where(func => !func.IsInterrupt)
                     .Where(func => referencedFuncs.Contains(func.Name))
                     .Where(func => !func.IsInline || func.Name == "main"))
        {
            CompileFunction(func);
        }

        // In release mode (no debug comments), shorten long generated symbol names
        // so the .asm file is easier to read. Full names are preserved in debug/linemap mode.
        if (!cfg.EmitDebugComments)
            ApplySymbolShortening(program);

        // Absolute-forwarding safety set: the SRAM homes of ISR-shared globals must
        // never have a load forwarded from a register -- an interrupt may rewrite
        // them between the store and the load. Cover up to 4 bytes per name (the
        // peephole works on addresses; over-excluding is harmless).
        var noForward = new HashSet<int>();
        foreach (var g in program.IsrSharedGlobals)
            if (_stackLayout.TryGetValue(g, out int isrOff))
                for (int b = 0; b < 4; b++)
                    noForward.Add(RamStart() + isrOff + b);

        // The T-flag-safe float thunks go in with the rest of the body, so the peephole and the
        // listing see them like any other code (#384).
        EmitFloatThunks();

        // The shared halt every Return in main jumps to: park the CPU with
        // interrupts off and the outputs holding their last state -- what
        // avr-libc's _exit does (cli + spin), and what __exn_halt already does
        // for the exception runtime. Emitted once, and only when a Return in
        // main survived the CFG pass, so a program that can never end pays
        // nothing for it. It goes through the peephole like everything else:
        // appended to `output` instead, its jump targets would be labels the
        // dead-temp-move pass cannot resolve, and that pass bails program-wide
        // on one unresolved jump. The spin needs a named label for the same
        // reason -- `rjmp .-2` has no label index entry either.
        if (_needsHalt)
        {
            EmitLabel("__pymcu_halt");
            Emit("CLI");
            EmitLabel("__pymcu_halt_spin");
            Emit("RJMP", "__pymcu_halt_spin");
        }

        var optimized = AvrPeephole.Optimize(_assembly, noForward, RamStart(), _outlinedSubroutines,
            _clobberingCallTargets);
        if (EmitBlockMapPath != null)
            // _pgob_* branch markers went in as comments so the peephole could
            // work through them; now that its position is final, each marker
            // becomes a real label so the assembler puts it in the symtab and
            // the driver can resolve its address from the ELF.
            foreach (var line in optimized)
                if (line.Type == AvrAsmLine.LineType.Comment && line.Content.StartsWith("_pgob_"))
                {
                    line.Type = AvrAsmLine.LineType.Label;
                    line.LabelText = line.Content;
                }
        foreach (var line in optimized)
            output.WriteLine(line.ToString());

        EmitDelayRuntime(output);
        EmitFlashArrayPool(output);
        if (program.NeedsGc) EmitGcRuntime(output);
        // needsExnRuntime / _usedExnCodes were collected before DCE: the walk is what
        // decides whether __pymcu_exn_tail survives to be called here.
        if (needsExnRuntime)
            EmitExnRuntime(output, _usedExnCodes, ChipName(), cfg,
                           emitTail: referencedFuncs.Contains("__pymcu_exn_tail"));
        WriteSymbolsIfRequested(optimized, program);
        WriteLineMapIfRequested(optimized);
        WriteVarMapIfRequested(program);
        WriteBlockMapIfRequested();
    }

    public override void EmitContextSave()
    {
        EmitComment("ISR prologue -- save context");
        // R0 is clobbered by every MUL; R1 is the zero register assumed by SBC/ADC after MUL.
        // avr-gcc saves both in every ISR to prevent corruption of the interrupted context.
        // Save the full caller-clobbered range the ISR body — or any function it calls — may
        // use as scratch. The earlier fixed set omitted R20/R21 (the 16-bit MUL accumulator),
        // R22/R23 (32-bit math and the 3rd/4th argument pair), and R30/R31 (the Z pointer for
        // array/flash access). An ISR using any of those silently corrupted the interrupted
        // code's value held there (e.g. a uint16 multiply in the ISR clobbered main's R20:R21).
        // R28/R29 (Y, the frame pointer) is used only as a base, never reassigned, so it is
        // preserved without saving; R2-R15 are the globally-unique named-var pool (an ISR only
        // touches its OWN names there, never the interrupted function's).
        foreach (var r in new[] { "R0", "R1", "R16", "R17", "R18", "R19", "R20", "R21",
                                  "R22", "R23", "R24", "R25", "R26", "R27", "R30", "R31" })
            Emit("PUSH", r);
        // R2-R15, the named-variable home pool, is callee-saved and this prologue's fixed set was
        // chosen before register allocation ran. A handler writes a pool register whenever the
        // allocator homed one of its locals there, and that register is not the handler's alone:
        // a function reachable from both an ISR and mainline code has one set of homes for both,
        // and an @inline expanded in both is the same dotted name in both. Push all of them here
        // and let TrimIsrContextSave take back the ones this body never touches, which costs a
        // handler that stays in the caller-saved set nothing (pymcu-avr#22).
        _isrExtraSaves = _isrHomeRegs;
        foreach (var r in _isrExtraSaves) Emit("PUSH", r);
        Emit("IN", "R16", "0x3F");
        Emit("PUSH", "R16");
        // Ensure R1 == 0 inside the ISR body (MUL may have left it non-zero in main).
        Emit("CLR", "R1");
    }

    public override void EmitContextRestore()
    {
        EmitComment("ISR epilogue -- restore context");
        Emit("POP", "R16");
        Emit("OUT", "0x3F", "R16");
        // Restore the R2-R15 homes saved by EmitContextSave, in reverse push order.
        for (int i = _isrExtraSaves.Count - 1; i >= 0; i--)
            Emit("POP", _isrExtraSaves[i]);
        foreach (var r in new[] { "R31", "R30", "R27", "R26", "R25", "R24", "R23", "R22",
                                  "R21", "R20", "R19", "R18", "R17", "R16", "R1", "R0" })
            Emit("POP", r);
    }

    public override void EmitInterruptReturn() => Emit("RETI");

    // The backend CLI populates TargetChip (not Chip); the in-process path sets Chip. Accept either.
    private string ChipName() => !string.IsNullOrEmpty(cfg.Chip) ? cfg.Chip : cfg.TargetChip;

    // Authoritative chip name for memory/core *layout* decisions (RAMSTART/RAMEND, vector slot
    // size). The build --target is the source of truth: the source's declared chip can fall back
    // to atmega328p for not-yet-ported parts, which would mislead ChipName() into ATmega layout.
    private string LayoutChip()
        => (!string.IsNullOrEmpty(cfg.TargetChip) ? cfg.TargetChip : cfg.Chip).ToLowerInvariant();

    private bool IsReducedCore() => LayoutChip().StartsWith("attiny");

    private AvrDevice? _device;

    private AvrDevice Device()
    {
        if (_device is { } cached) return cached;
        var chip = LayoutChip();
        if (!AvrDevices.TryGet(chip, out var device))
            throw new Exception(
                $"unknown AVR chip '{chip}': no SRAM layout for it in the backend catalog. " +
                "Add its RAM start and JMP/CALL support to AvrDevices.");
        _device = device;
        return device;
    }

    // The chip's SRAM and flash sizes, carried in the .mir from the device_info() call in
    // the chip file. The catalog above holds only what device_info does not declare: where
    // SRAM begins and whether the core has JMP/CALL. It used to hold the two sizes as well,
    // because cfg.FlashSize was never filled and LargeFlash therefore fell back to a
    // hardcoded list of chip names -- two sources of truth for one number, which is what
    // this field replaces.
    private DeviceGeometry? _geometry;

    private DeviceGeometry Geometry =>
        _geometry ?? throw new InvalidOperationException(
            "AVR codegen read the device geometry before Compile() set it (internal error).");

    // First SRAM byte in the data space (0x60 on ATtiny, 0x100 on most ATmega, 0x200 on the
    // parts with extended I/O). Mirrors the toolchain's _RAMSTART table (avrgas.py) so the
    // codegen and the linker agree.
    private int RamStart() => Device().RamStart;

    private bool HasJmpCall() => Device().HasJmpCall;

    // Frame-slot access. LDD/STD Y+q encodes a 6-bit displacement (q = 0..63); a program
    // whose static frame layout grows past that (deep call overlays, many wide locals)
    // needs absolute LDS/STS instead -- Y stays parked at _stack_base (= RamStart()), so
    // the absolute address is RamStart() + offset. 2 words instead of 1, only paid by the
    // slots beyond the window.
    private void EmitSlotLoad(string reg, int offset)
    {
        if (offset <= 63) Emit("LDD", reg, $"Y+{offset}");
        else Emit("LDS", reg, $"0x{RamStart() + offset:X4}");
    }

    private void EmitSlotStore(int offset, string reg)
    {
        if (offset <= 63) Emit("STD", $"Y+{offset}", reg);
        else Emit("STS", $"0x{RamStart() + offset:X4}", reg);
    }

    // Last usable SRAM byte = where the hardware stack pointer is initialised.
    private int RamEnd()
        => RamStart() + Geometry.RequireRamSize("set the stack pointer and RAMEND") - 1;

    // Parts with > 64 KB flash (e.g. atmega2560) need RAMPZ + ELPM to reach tables the linker
    // places above byte address 0xFFFF; plain LPM only uses the 16-bit Z. RAMPZ is IO 0x3B.
    private bool LargeFlash
        => Geometry.RequireFlashSize("choose between LPM and ELPM for flash tables") > 0x10000;

    // RFC 0013 (docs/rfcs/0013-memory-model.md, PyMCU-rfc13), phase 0's
    // IsCompilerMintedStaticToken (a name-shape sweep for a compiler-minted
    // anonymous-instance token, `main.__cN...`, that the frontend's
    // module-instance tracking did not walk into) was removed in phase 0b:
    // program.StaticFields is now populated unconditionally by the frontend for
    // every `self.field`/`obj.field` store, so there is no longer a class of
    // static field this backend must catch by guessing at a name's spelling --
    // see StaticFields's own doc comment in Tacky.cs and the notes beside
    // _bssSize and staticNames above.

    // Parse "R12" -> 12; pointer tokens "X"/"Y"/"Z" (and their +/- forms) -> the pair's low reg
    // (26/28/30); else -1. Used by the ISR-save trimmer to learn which registers a body touches.
    private static int ParseRegToken(string s)
    {
        if (string.IsNullOrEmpty(s)) return -1;
        char c0 = s[0];
        if (c0 == 'R' && int.TryParse(s.AsSpan(1), out int n)) return n;
        if (s.Contains('X')) return 26;
        if (s.Contains('Z')) return 30;
        if (s.Contains('Y')) return 28;
        return -1;
    }

    private static void AddTouched(string op, HashSet<int> set)
    {
        int r = ParseRegToken(op);
        if (r < 0) return;
        set.Add(r);
        // Pointer tokens and (handled at call site) word ops occupy a register pair.
        if (op.Length > 0 && (op[0] == 'X' || op[0] == 'Y' || op[0] == 'Z')) set.Add(r + 1);
    }

    // Shrinks the conservative ISR context save (R0,R1,R16-R27,R30,R31, every R2-R15 home in the
    // program, SREG) to the registers the handler body actually uses. Purely subtractive: it
    // removes a PUSH and the matching POP(s) only for a register the body provably never touches,
    // so it can never drop a needed save. R1 and R16 are always kept (R16 backs the SREG save, R1
    // is the zero register the prologue clears); if the body makes ANY call, the full set is kept
    // (the callee may clobber anything caller-saved, pool homes included).
    //
    // Touching either half of a 16-bit home keeps both halves: the codegen reaches the pair through
    // MOVW and through the two byte registers, and a home is written as a whole.
    private void TrimIsrContextSave(int start, int end)
    {
        var used = new HashSet<int>();
        bool hasCall = false, hasMul = false;
        for (int i = start; i < end; i++)
        {
            var ln = _assembly[i];
            if (ln.Type != AvrAsmLine.LineType.Instruction) continue;
            string m = ln.Mnemonic;
            if (m is "PUSH" or "POP") continue;                                   // context-save itself
            if ((m == "IN" || m == "OUT") && (ln.Op1 == "0x3F" || ln.Op2 == "0x3F")) continue; // SREG save
            if (m is "CALL" or "RCALL" or "ICALL" or "EICALL") hasCall = true;
            if (m.StartsWith("MUL") || m.StartsWith("FMUL")) hasMul = true;
            AddTouched(ln.Op1, used);
            AddTouched(ln.Op2, used);
            // Word ops touch the high half of their register pair implicitly.
            if (m is "MOVW" or "ADIW" or "SBIW")
            {
                int a = ParseRegToken(ln.Op1); if (a >= 0) used.Add(a + 1);
                if (m == "MOVW") { int b = ParseRegToken(ln.Op2); if (b >= 0) used.Add(b + 1); }
            }
        }
        if (hasMul) { used.Add(0); used.Add(1); }
        // A 16-bit home is written as a whole; either half being touched keeps both.
        foreach (int r in used.ToList())
            if (_isrHomePartner.TryGetValue(r, out int partner)) used.Add(partner);
        if (hasCall) return;   // a callee may clobber any caller-saved register — keep the full save

        // Trimmable = the caller-saved registers the save covers, minus the always-kept R1/R16,
        // plus every R2-R15 home the prologue pushed that this body never touches.
        var drop = new HashSet<int>();
        foreach (var r in new[] { 0, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 30, 31 })
            if (!used.Contains(r)) drop.Add(r);
        for (int r = 2; r <= 15; r++)
            if (!used.Contains(r)) drop.Add(r);
        if (drop.Count == 0) return;

        for (int i = start; i < end; i++)
        {
            var ln = _assembly[i];
            if (ln.Type == AvrAsmLine.LineType.Instruction && ln.Mnemonic is "PUSH" or "POP"
                && ParseRegToken(ln.Op1) is int rr && drop.Contains(rr))
                _assembly[i] = AvrAsmLine.MakeEmpty();
        }
    }

    private void CompileFunction(Function func)
    {
        _currentFunction = func;
        _pgoContainer = func.Name;
        _tmpRegLayout = AvrLinearScan.Allocate(func);
        foreach (var (name, _) in _tmpRegLayout)
            _allTmpRegNames.Add(name);

        DetectDivModFusions(func);
        DetectBytePackFusions(func);

        int funcAsmStart = _assembly.Count;
        EmitLabel(func.Name);
        RecordBlockMapBoundary(func.Name, func.Name, entry: true);

        if (func.IsInterrupt && !func.IsNaked) EmitContextSave();

        if (func.Name == "main")
        {
            Emit("CLR", "R1");
            Emit("LDI", "R16", "hi8(RAMEND)");
            Emit("OUT", "0x3E", "R16");
            Emit("LDI", "R16", "lo8(RAMEND)");
            Emit("OUT", "0x3D", "R16");
            Emit("LDI", "R28", "lo8(_stack_base)");
            Emit("LDI", "R29", "hi8(_stack_base)");
            if (_bssSize > 0)
            {
                var bssLoop = MakeLabel("L_BSS_LOOP");
                var bssEnd  = MakeLabel("L_BSS_END");
                Emit("LDI", "R26", "lo8(_stack_base)");
                Emit("LDI", "R27", "hi8(_stack_base)");
                Emit("LDI", "R30", "lo8(_bss_end)");
                Emit("LDI", "R31", "hi8(_bss_end)");
                Emit("CP",  "R26", "R30");
                Emit("CPC", "R27", "R31");
                Emit("BREQ", bssEnd);
                EmitLabel(bssLoop);
                Emit("ST", "X+", "R1");
                Emit("CP",  "R26", "R30");
                Emit("CPC", "R27", "R31");
                Emit("BRNE", bssLoop);
                EmitLabel(bssEnd);
            }
            // The R2-R15 pool holds every name the allocator gives a persistent,
            // whole-program-life home instead of a stack slot -- including a
            // singleton object's escaping field, such as busio.I2C's
            // self._locked backing try_lock()/unlock(). That field's own
            // initializing store (self._locked = 0 in I2C.__init__) is written
            // and read under DIFFERENT IR names before this allocation ever
            // happens (inline expansion spells the same field differently at
            // each call site; NameResolution.cs's own header says fields are
            // deliberately out of its scope today), so a dead-store pass
            // upstream can drop the one write that looks locally unread and
            // never learn the two spellings were the same physical home. R1
            // gets this same "starts at zero" guarantee unconditionally right
            // above; every pool register deserves it for the identical reason
            // _bss_end does: avr8sharp already zeroes fresh registers, same as
            // fresh SRAM, so this is invisible in every emulator-only test,
            // and a real ATmega328P's R2-R15 are as undefined at reset as its
            // SRAM. Found diagnosing PyMCU-gemlife-lockinit: `while not
            // try_lock(): pass` never exits if the register try_lock() and
            // unlock() share happens to power up nonzero, hanging before any
            // I2C traffic with no message on serial.
            foreach (var r in _allPoolHomeRegs)
                Emit("EOR", r, r);
            if (_needsGc)
            {
                Emit("CALL", "gc_init");
                // Global GC_REF slots are roots for the program's whole life: no
                // function may scope one's liveness to a call (a __module_init that
                // unrooted its globals on the way out left their slots pointing at
                // freed memory after the first collection). Seed them here, once,
                // before any __module_init call binds an object to the slot. BSS is
                // already zeroed, so every seeded slot reads null until then.
                // The shadow stack is empty at this point, so each seed is a pair
                // of direct stores to its compile-time-known index -- the dynamic
                // EmitShadowStackPush sequence would spend ~28 bytes per root
                // re-deriving an address that is constant here.
                for (int i = 0; i < _gcRefGlobals.Count; i++)
                {
                    int sramAddr = GetGcRefSramAddr(_gcRefGlobals[i]);
                    EmitComment($"gc_root seed: {_gcRefGlobals[i]} @ 0x{sramAddr:X4}");
                    Emit("LDI", "R16", $"lo8(0x{sramAddr:X4})");
                    Emit("STS", $"_gc_ss_base+{2 * i}", "R16");
                    Emit("LDI", "R16", $"hi8(0x{sramAddr:X4})");
                    Emit("STS", $"_gc_ss_base+{2 * i + 1}", "R16");
                }
                if (_gcRefGlobals.Count > 0)
                {
                    Emit("LDI", "R16", $"{_gcRefGlobals.Count}");
                    Emit("STS", "_gc_ss_top_addr", "R16");
                }
            }
        }

        if (!func.IsInterrupt && func.Name != "main" && func.Params.Count > 0)
        {
            // Same size list the call sites use, so the layout below is the layout the
            // caller computed -- including the call-site width merge above, which is the
            // only place a never-referenced parameter's width can come from.
            var paramSizes = _functionParamSizes.TryGetValue(func.Name, out var fps)
                ? fps
                : func.Params.Select(p => _varSizes.TryGetValue(p, out var psz0) ? psz0 : 1).ToList();
            var argLocs = AssignArgLocations(paramSizes, out _,
                tagIndexes: _functionTagParams.GetValueOrDefault(func.Name));
            for (var k = 0; k < func.Params.Count; k++)
            {
                var pname = func.Params[k];
                bool p16 = _varSizes.TryGetValue(pname, out int psz) && psz == 2;
                bool p32 = _varSizes.TryGetValue(pname, out int psz32) && psz32 == 4;
                bool pFloat = p32 && _varIsFloat.Contains(pname);

                // Spilled parameter (<= 2 bytes, see AssignArgLocations): read it from the SRAM
                // overflow region into its home register or stack slot. Staged through R26 (free
                // at function entry). Floats/uint32 never spill, so only 1-2 byte widths appear here.
                if (!argLocs[k].IsReg)
                {
                    int spillOff = argLocs[k].SpillOffset;
                    if (_regLayout.TryGetValue(pname, out var sr))
                    {
                        Emit("LDS", sr, $"_arg_spill + {spillOff}");
                        if (p16) Emit("LDS", GetHighReg(sr), $"_arg_spill + {spillOff + 1}");
                    }
                    else if (_stackLayout.TryGetValue(pname, out int soff))
                    {
                        if (!IsVariableReadInBody(pname, func.Body)) continue;
                        // EmitSlotStore falls back to absolute STS beyond the Y+63 window
                        // (and uses RamStart(), fixing the old hardcoded 0x0100 on ATtiny).
                        Emit("LDS", "R26", $"_arg_spill + {spillOff}");
                        EmitSlotStore(soff, "R26");
                        if (p16)
                        {
                            Emit("LDS", "R26", $"_arg_spill + {spillOff + 1}");
                            EmitSlotStore(soff + 1, "R26");
                        }
                    }
                    continue;
                }

                // Float ABI: first float arg is in R22(byte0):R23(byte1):R24(byte2):R25(byte3).
                // uint32 ABI: first arg is in R24(byte0):R25(byte1):R22(byte2):R23(byte3).
                // For floats, use R22 as base; for uint32, use R24 as base.
                string aR = pFloat && k == 0 ? "R22" : argLocs[k].Reg;
                if (_regLayout.TryGetValue(pname, out var r))
                {
                    if (aR != r) Emit("MOV", r, aR);
                    if (p16 || p32) Emit("MOV", GetHighReg(r), GetHighReg(aR));
                    if (p32)
                    {
                        // For float k==0: bytes 2 and 3 are in R24 and R25.
                        // For uint32 k==0: bytes 2 and 3 are in R22 and R23.
                        string aR2 = pFloat && k == 0 ? "R24" : (k == 0 ? "R22" : $"R{int.Parse(aR[1..]) + 2}");
                        string aR3 = pFloat && k == 0 ? "R25" : (k == 0 ? "R23" : $"R{int.Parse(aR[1..]) + 3}");
                        Emit("MOV", $"R{int.Parse(r[1..]) + 2}", aR2);
                        Emit("MOV", $"R{int.Parse(r[1..]) + 3}", aR3);
                    }
                }
                else if (_stackLayout.TryGetValue(pname, out int off))
                {
                    // Skip if the parameter is never read as an IR Variable in this function body.
                    // Covers pure-asm functions whose bodies use calling-convention registers directly.
                    if (!IsVariableReadInBody(pname, func.Body))
                        continue;
                    int pSize = p32 ? 4 : (p16 ? 2 : 1);
                    bool nearY = off + (pSize - 1) < 64;
                    if (nearY)
                    {
                        EmitSlotStore(off, aR);
                        if (p16 || p32) EmitSlotStore(off + 1, GetHighReg(aR));
                        if (p32)
                        {
                            string aR2 = pFloat && k == 0 ? "R24" : (k == 0 ? "R22" : $"R{int.Parse(aR[1..]) + 2}");
                            string aR3 = pFloat && k == 0 ? "R25" : (k == 0 ? "R23" : $"R{int.Parse(aR[1..]) + 3}");
                            EmitSlotStore(off + 2, aR2);
                            EmitSlotStore(off + 3, aR3);
                        }
                    }
                    else
                    {
                        var abs = RamStart() + off;
                        Emit("STS", $"0x{abs:X4}", aR);
                        if (p16 || p32) Emit("STS", $"0x{abs + 1:X4}", GetHighReg(aR));
                        if (p32)
                        {
                            string aR2 = pFloat && k == 0 ? "R24" : (k == 0 ? "R22" : $"R{int.Parse(aR[1..]) + 2}");
                            string aR3 = pFloat && k == 0 ? "R25" : (k == 0 ? "R23" : $"R{int.Parse(aR[1..]) + 3}");
                            Emit("STS", $"0x{abs + 2:X4}", aR2);
                            Emit("STS", $"0x{abs + 3:X4}", aR3);
                        }
                    }
                }
            }
        }

        // --- Outlining pre-scan ---
        // Find all InlineExpansionMarker groups in the function body.
        // Any group with 1+ occurrences gets outlined: first copy becomes a subroutine,
        // all occurrences (including the first) are replaced with RCALL.
        var inlineGroups = new Dictionary<string, List<(int start, int end)>>();
        {
            var openRegions = new Stack<(string FuncName, int Start)>();
            for (int k = 0; k < func.Body.Count; k++)
            {
                if (func.Body[k] is InlineExpansionMarker km)
                {
                    if (!km.IsEnd)
                    {
                        openRegions.Push((km.FuncName, k));
                    }
                    else if (openRegions.Count > 0)
                    {
                        var (fn, start) = openRegions.Pop();
                        if (!inlineGroups.ContainsKey(fn))
                            inlineGroups[fn] = new();
                        inlineGroups[fn].Add((start, k));
                    }
                }
            }
        }

        // A region whose result is produced DIRECTLY by a trailing Call (a "passthrough", e.g.
        // `def run_it(self): return self.hook()`) must NOT be outlined: the callee leaves its
        // result in the return registers (R24:R25), the region's result temp coalesces with them,
        // and the outliner emits no move -- but the outlined call site reads the result from the
        // temp's own register (R16:R17), which the subroutine never writes => garbage. Keeping such
        // a region inline lets the call result be consumed in the caller's own allocation context.
        bool RegionIsCallPassthrough(int start, int end)
        {
            for (int k = end - 1; k > start; k--)   // last real instruction before the end marker
            {
                var si = func.Body[k];
                if (si is DebugLine or InlineExpansionMarker) continue;
                // A Call with a live TagDst is a passthrough even when the payload
                // Dst is NoneVal: the tag byte is a second live-out the outlined
                // subroutine would have to return through the same registers.
                return si is Call { Dst: not NoneVal } or Call { TagDst: not null };
            }
            return false;
        }

        // An outlined region becomes an RCALL'd subroutine, so no control-flow edge may cross
        // its boundary. A jump OUT abandons the frame: when the outside code reaches a Return,
        // its RET pops the RCALL's own return address and lands back in the caller mid-body --
        // a `try`/`except` inside a real function swallowed an OSError exactly that way (the
        // expansion's BranchOnError jumped to the parent's catch dispatch, whose SET;RET
        // returned to just past the RCALL, where the happy path CLT'd the pending error and
        // the probe "succeeded"). A jump IN is no better: it enters the subroutine mid-body
        // and the subroutine's own RET returns to the wrong frame. Regions that are not
        // control-flow-self-contained stay inline.
        static IEnumerable<string> JumpTargetsOf(Instruction i) => i switch
        {
            Jump j                     => new[] { j.Target },
            JumpIfZero j               => new[] { j.Target },
            JumpIfNotZero j            => new[] { j.Target },
            JumpIfEqual j              => new[] { j.Target },
            JumpIfNotEqual j           => new[] { j.Target },
            JumpIfLessThan j           => new[] { j.Target },
            JumpIfLessOrEqual j        => new[] { j.Target },
            JumpIfGreaterThan j        => new[] { j.Target },
            JumpIfGreaterOrEqual j     => new[] { j.Target },
            JumpIfBitSet j             => new[] { j.Target },
            JumpIfBitClear j           => new[] { j.Target },
            BranchOnError b            => new[] { b.ErrorLabel },
            SignalError { CatchLabel: string cl } => new[] { cl },
            _                          => Array.Empty<string>(),
        };

        bool RegionCrossesControlFlow(int start, int end)
        {
            var inside = new HashSet<string>();
            for (int k = start + 1; k < end; k++)
                if (func.Body[k] is Label l) inside.Add(l.Name);
            for (int k = 0; k < func.Body.Count; k++)
            {
                bool kInside = k > start && k < end;
                foreach (var target in JumpTargetsOf(func.Body[k]))
                    if (inside.Contains(target) != kInside) return true;
            }
            return false;
        }

        // The outliner emits ONE occurrence as the subroutine and RCALLs all of them, so every
        // occurrence must be byte-identical -- otherwise an occurrence that differs (e.g. a force-
        // inlined method whose result temp lands in a different stack slot per call site) reads its
        // result from a location the shared body never writes (deep-inheritance go() called twice
        // returned the right value once, then 0). Only share occurrences that compare equal.
        bool RangesIdentical(List<(int start, int end)> ranges)
        {
            if (ranges.Count <= 1) return true;
            List<Instruction> Body(int s, int e)
            {
                var b = new List<Instruction>();
                for (int k = s + 1; k < e; k++)
                    if (func.Body[k] is not DebugLine) b.Add(func.Body[k]);
                return b;
            }
            var first = Body(ranges[0].start, ranges[0].end);
            for (int r = 1; r < ranges.Count; r++)
            {
                var other = Body(ranges[r].start, ranges[r].end);
                if (other.Count != first.Count) return false;
                for (int j = 0; j < first.Count; j++)
                    if (!Equals(first[j], other[j])) return false;
            }
            return true;
        }

        // Map funcName → subroutine label; collect subroutine body ranges.
        var outlinedLabels = new Dictionary<string, string>();
        var pendingSubroutines = new List<(string label, int start, int end)>();
        foreach (var (fname, ranges) in inlineGroups)
        {
            if (ranges.Any(r => RegionIsCallPassthrough(r.start, r.end))) continue;  // keep inline
            if (ranges.Any(r => RegionCrossesControlFlow(r.start, r.end))) continue; // keep inline
            if (!RangesIdentical(ranges)) continue;                                  // keep inline
            var label = MakeLabel("_pymcu_outline");
            outlinedLabels[fname] = label;
            _outlinedSubroutines.Add(label);
            // Body range: [ranges[0].start + 1, ranges[0].end) (exclusive of markers)
            pendingSubroutines.Add((label, ranges[0].start + 1, ranges[0].end));
        }

        // --- Main compilation loop with outlining ---
        // A marked region is either OUTLINED (replaced by an RCALL here, body emitted once as a
        // subroutine) or kept INLINE (body emitted here). The skip stack tracks, per open marker,
        // whether its body is being skipped (because it was outlined) or emitted inline. A region
        // NOT in outlinedLabels must be emitted inline -- the old code unconditionally skipped
        // every marked region, silently DROPPING any region we chose not to outline.
        bool emittedEpilogue = false;
        var skipStack = new Stack<bool>();
        bool Skipping() => skipStack.Count > 0 && skipStack.Peek();
        for (int bi = 0; bi < func.Body.Count; bi++)
        {
            var instr = func.Body[bi];
            if (func.IsInterrupt && !func.IsNaked && instr is Return)
            {
                if (!Skipping())
                {
                    EmitContextRestore();
                    Emit("RETI");
                    emittedEpilogue = true;
                }
                continue;
            }

            if (instr is InlineExpansionMarker iem)
            {
                if (!iem.IsEnd)
                {
                    if (!Skipping() && outlinedLabels.TryGetValue(iem.FuncName, out var rcallLabel))
                    {
                        Emit("RCALL", rcallLabel);
                        skipStack.Push(true);   // outlined: skip the inline body
                    }
                    else
                    {
                        skipStack.Push(Skipping());  // inline (false) or stay inside a skipped region
                    }
                }
                else
                {
                    if (skipStack.Count > 0) skipStack.Pop();
                }
                continue;
            }

            if (Skipping()) continue;

            int consumed = TryCompileFillRun(func.Body, bi, func.Body.Count);
            if (consumed > 0) { bi += consumed - 1; continue; }

            CompileInstruction(instr);
        }

        if (func.IsInterrupt && !func.IsNaked && !emittedEpilogue)
        {
            EmitContextRestore();
            Emit("RETI");
        }

        // Trim the (conservative) ISR context save down to the registers this handler's body
        // actually clobbers — recovers the size of trivial handlers without losing the
        // correctness of the full save (it only ever REMOVES a push/pop of an unused register).
        if (func.IsInterrupt && !func.IsNaked)
            TrimIsrContextSave(funcAsmStart, _assembly.Count);

        // --- Emit pending subroutines after the function body ---
        foreach (var (label, start, end) in pendingSubroutines)
        {
            EmitLabel(label);
            _pgoContainer = label;
            RecordBlockMapBoundary(label, label, entry: true);
            _inOutlinedBody = true;
            var subSkip = new Stack<bool>();
            bool SubSkipping() => subSkip.Count > 0 && subSkip.Peek();
            for (int i = start; i < end; i++)
            {
                var si = func.Body[i];
                if (si is InlineExpansionMarker sim)
                {
                    if (!sim.IsEnd)
                    {
                        if (!SubSkipping() && outlinedLabels.TryGetValue(sim.FuncName, out var sl))
                        {
                            Emit("RCALL", sl);
                            subSkip.Push(true);
                        }
                        else subSkip.Push(SubSkipping());
                    }
                    else if (subSkip.Count > 0) subSkip.Pop();
                    continue;
                }
                if (SubSkipping()) continue;
                int subConsumed = TryCompileFillRun(func.Body, i, end);
                if (subConsumed > 0) { i += subConsumed - 1; continue; }
                CompileInstruction(si);
            }
            Emit("RET");
            _inOutlinedBody = false;
        }
    }

    private void CompileInstruction(Instruction instr)
    {
        switch (instr)
        {
            case Return r: CompileReturn(r); break;
            case Jump j: Emit("RJMP", j.Target); break;
            case JumpIfZero jz: EmitPgoBranchMarker(jz.Target); CompileJumpIfZero(jz); break;
            case JumpIfNotZero jnz: EmitPgoBranchMarker(jnz.Target); CompileJumpIfNotZero(jnz); break;
            case Label l:
                EmitLabel(l.Name);
                RecordBlockMapBoundary(_pgoContainer, l.Name, entry: false);
                break;
            case DebugLine d:
                if (cfg.EmitDebugComments)
                    EmitComment(string.IsNullOrEmpty(d.SourceFile)
                        ? $"Line {d.Line}: {d.Text}"
                        : $"{d.SourceFile}:{d.Line}: {d.Text}");
                if (!string.IsNullOrEmpty(d.SourceFile) && !d.IsInline)
                {
                    _assembly.Add(AvrAsmLine.MakeDebugMarker(d.SourceFile, d.Line));
                    // Kept for diagnostics: a backend refusal reaches the user as bare text,
                    // and "not supported" with no file and no line is not actionable. The
                    // non-inline position is the one the reader can find, an inline one points
                    // into the stdlib.
                    _lastSourceFile = d.SourceFile;
                    _lastSourceLine = d.Line;
                }
                break;
            case JumpIfEqual je: EmitPgoBranchMarker(je.Target); CompileCompareJump(je.Src1, je.Src2, "BREQ", je.Target); break;
            case JumpIfNotEqual jne: EmitPgoBranchMarker(jne.Target); CompileCompareJump(jne.Src1, jne.Src2, "BRNE", jne.Target); break;
            case JumpIfLessThan jlt: EmitPgoBranchMarker(jlt.Target); CompileCompareJump(jlt.Src1, jlt.Src2, IsSignedComparison(jlt.Src1, jlt.Src2) ? "BRLT" : "BRLO", jlt.Target); break;
            case JumpIfLessOrEqual jle: EmitPgoBranchMarker(jle.Target); CompileLessOrEqual(jle); break;
            case JumpIfGreaterThan jgt: EmitPgoBranchMarker(jgt.Target); CompileGreaterThan(jgt); break;
            case JumpIfGreaterOrEqual jge: EmitPgoBranchMarker(jge.Target); CompileCompareJump(jge.Src1, jge.Src2, IsSignedComparison(jge.Src1, jge.Src2) ? "BRGE" : "BRSH", jge.Target); break;
            case Call c: CompileCall(c); break;
            case IndirectCall ic: CompileIndirectCall(ic); break;
            case VirtualCall vc: CompileVirtualCall(vc); break;
            case Copy cp: CompileCopy(cp); break;
            case Bitcast bc: CompileBitcast(bc); break;
            case LoadIndirect li: CompileLoadIndirect(li); break;
            case StoreIndirect si: CompileStoreIndirect(si); break;
            case Unary u: CompileUnary(u); break;
            case Binary b: CompileBinary(b); break;
            case BitSet bs: CompileBitSet(bs); break;
            case BitClear bc: CompileBitClear(bc); break;
            case BitCheck bck: CompileBitCheck(bck); break;
            case BitWrite bw: CompileBitWrite(bw); break;
            case JumpIfBitSet jbs: EmitPgoBranchMarker(jbs.Target); CompileJumpIfBitSet(jbs); break;
            case JumpIfBitClear jbc: EmitPgoBranchMarker(jbc.Target); CompileJumpIfBitClear(jbc); break;
            case AugAssign aa: CompileAugAssign(aa); break;
            case InlineAsm asm2:
                if (asm2.Operands == null || asm2.Operands.Count == 0)
                {
                    _assembly.Add(AvrAsmLine.MakeRaw(InterpolateAsmSymbols(asm2.Code)));
                }
                else
                {
                    CompileInlineAsmWithConstraints(asm2);
                }
                break;
            case ArrayLoad al: CompileArrayLoad(al); break;
            case ArrayLoadFlash alf: CompileArrayLoadFlash(alf); break;
            case FlashLoadPtr flp: CompileFlashLoadPtr(flp); break;
            case FlashData fd: _flashArrayPool[fd.Name] = fd.Bytes; break;
            case ArrayStore ast: CompileArrayStore(ast); break;
            case BytearrayLoad bl: CompileBytearrayLoad(bl); break;
            case BytearrayStore bs2: CompileBytearrayStore(bs2); break;
            case GcAlloc ga:  CompileGcAlloc(ga);  break;
            case GcRoot gr:   CompileGcRoot(gr);   break;
            case GcUnroot gu: CompileGcUnroot(gu); break;
            case SignalError se: CompileSignalError(se); break;
            case SignalSuccess: CompileSignalSuccess(); break;
            case BranchOnError boe: EmitPgoBranchMarker(boe.ErrorLabel); CompileBranchOnError(boe); break;

            // Every IR instruction must be handled explicitly (or consumed earlier, like
            // InlineExpansionMarker in CompileFunction). A silent fall-through here miscompiles.
            default:
                throw Unsupported(
                    $"AVR backend: unhandled IR instruction '{instr.GetType().Name}'. " +
                    "Add an explicit case (or a documented no-op) for it.");
        }
    }

    // RFC 0009 section 4: the union-member tag byte of an Optional return rides in
    // the register after the payload in the return run -- R25 after an 8-bit
    // payload in R24, R22 after a 16-bit R24:R25, R20 after a 32-bit/float
    // payload in R24,R25,R22,R23.
    private static string TagReturnReg(DataType payloadType) => payloadType.SizeOf() switch
    {
        >= 4 => "R20",
        2 => "R22",
        _ => "R25",
    };

    // Load a tagged-union return payload: the member's bytes into the low bytes of
    // the WIDEST member's register run. A float payload run is byte0-first at R22
    // (the GCC order StoreFloatFromRegs reads back); an integer run is byte0-first
    // at R24. The member keeps its own width -- bytes above it are don't-care.
    private void LoadUnionPayloadIntoRegs(Val val, DataType memberType, DataType widestType)
    {
        if (memberType == DataType.FLOAT) { LoadFloatIntoRegs(val); return; }
        if (widestType == DataType.FLOAT)
        {
            // Float run: byte0..3 live in R22,R23,R24,R25 -- base R22 with the
            // member's own width lands its bytes in the low payload positions.
            LoadIntoReg(val, "R22", memberType);
            return;
        }
        LoadIntoReg(val, "R24", memberType);
    }

    private void CompileReturn(Return r)
    {
        if (r.Value is not NoneVal)
        {
            var declared = _currentFunction?.ReturnType;
            // A declared type StringToDataType cannot map (`-> tuple`, `-> list[T]`,
            // `-> array.array`) stays UNKNOWN -- 1 byte -- while the value the body
            // returns is a GC pointer. Marshal by the value's width then: sizing the
            // return run from UNKNOWN handed the caller only the pointer's low byte.
            // Only pointer-class values override the declaration: a caller reading
            // an UNKNOWN return takes one byte, so a wider scalar here would be a
            // byte nobody consumes.
            var valueType = GetValType(r.Value);
            var returnType = declared == null
                || (declared == DataType.UNKNOWN
                    && valueType is DataType.GC_REF or DataType.FUNCREF)
                ? valueType
                : declared.Value;
            if (r.Tag != null)
            {
                // RFC 0009 phase 3: the payload is the widest member's storage and a
                // return reports the member index in the tag. A constant tag names
                // the member being returned -- its bytes go into the LOW payload
                // registers at the member's own width, raw (never a numeric
                // conversion: the caller re-reads them as that member, not as the
                // widest type). A non-constant tag means the value being forwarded
                // is already a whole union payload, so it loads at the widest width.
                DataType memberType =
                    r.Tag is Constant tc && _currentFunction?.ReturnMembers is { } rm
                        && tc.Value >= 0 && tc.Value < rm.Count
                    ? DataTypeExtensions.StringToDataType(rm[(int)tc.Value])
                    : returnType;
                LoadUnionPayloadIntoRegs(r.Value, memberType, returnType);
            }
            else if (returnType == DataType.FLOAT)
                LoadFloatIntoRegs(r.Value);
            else
                LoadIntoReg(r.Value, "R24", returnType);
        }

        // `return None` in a tagged function skips the payload load above, but the
        // tag still has to reach the caller -- on that path it is the only byte
        // the caller reads.
        if (r.Tag != null)
        {
            var declaredTag = _currentFunction?.ReturnType;
            var tagValueType = r.Value is not NoneVal ? GetValType(r.Value) : declaredTag ?? DataType.UINT8;
            var payloadType = declaredTag == null
                || (declaredTag == DataType.UNKNOWN
                    && tagValueType is DataType.GC_REF or DataType.FUNCREF)
                ? tagValueType
                : declaredTag.Value;
            LoadIntoReg(r.Tag, TagReturnReg(payloadType), DataType.UINT8);
        }

        // Inject CLT before RET in every CanFail function's happy path.
        // This guarantees T == 0 when the caller reads the flag, regardless of
        // which other CanFail callees the function may have called along the way.
        // ISRs are excluded: (a) they cannot be CanFail (enforced by CanFailAnalyzer)
        // and (b) SREG is restored from the saved context by EmitContextRestore().
        if ((_currentFunction?.CanFail ?? false) && !(_currentFunction?.IsInterrupt ?? false))
            Emit("CLT");

        if (_currentFunction?.IsNaked ?? false)
            return;

        // A Return in the entry function is program termination, not a subroutine
        // exit: main is reached by RJMP with an empty hardware stack, so a RET
        // here pops unimplemented SRAM past RAMEND and jumps to whatever those
        // bytes hold -- a reboot loop or a wild PC. Jump to the shared halt
        // instead (emitted once at the end of the image), the avr-libc _exit
        // idiom. JMP is range-safe on every core; -mrelax shrinks it to RJMP
        // where the halt is in range. An outlined body lifted out of main is a
        // called subroutine, so its Returns keep their RET.
        if (_currentFunction?.Name == "main" && !_inOutlinedBody)
        {
            Emit("JMP", "__pymcu_halt");
            _needsHalt = true;
        }
        else
        {
            Emit("RET");
        }
    }

    private void CompileJumpIfZero(JumpIfZero jz)
    {
        var type = GetValType(jz.Condition);
        LoadIntoReg(jz.Condition, "R24", type);

        if (type.SizeOf() == 4)
        {
            Emit("OR", "R24", "R25");
            Emit("OR", "R24", "R22");
            Emit("OR", "R24", "R23");
            EmitBranch("BREQ", jz.Target);
        }
        else if (type.SizeOf() == 2)
        {
            Emit("OR", "R24", "R25"); // Combine low and high, this sets the Z flag
            EmitBranch("BREQ", jz.Target);
        }
        else
        {
            Emit("TST", "R24"); // Only test if it's an 8-bit value
            EmitBranch("BREQ", jz.Target);
        }
    }

    private void CompileJumpIfNotZero(JumpIfNotZero jnz)
    {
        var type = GetValType(jnz.Condition);
        LoadIntoReg(jnz.Condition, "R24", type);
        // OR R24, R25 already sets the Z flag for 16-bit values; no separate TST needed.
        if (type.SizeOf() == 4) { Emit("OR", "R24", "R25"); Emit("OR", "R24", "R22"); Emit("OR", "R24", "R23"); }
        else if (type.SizeOf() == 2) Emit("OR", "R24", "R25");
        else Emit("TST", "R24");
        EmitBranch("BRNE", jnz.Target);
    }

    // 16-bit compare against a compile-time constant.
    // When the constant fits in one byte (hi==0), use CPI+CPC R1 (saves 2 LDI words).
    // R1 is the AVR zero register and is always 0 in PyMCU-generated code.
    private void Emit16BitCompareConstant(int val)
    {
        if ((val & 0xFF00) == 0)
        {
            Emit("CPI", "R24", $"{val & 0xFF}");
            Emit("CPC", "R25", "R1");
        }
        else
        {
            Emit("LDI", "R18", $"{val & 0xFF}");
            Emit("LDI", "R19", $"{(val >> 8) & 0xFF}");
            Emit("CP",  "R24", "R18");
            Emit("CPC", "R25", "R19");
        }
    }

    // A comparison runs at the width of the WIDER operand: a constant on the left
    // (`65534 == v` with v an int32) is typed by its magnitude and must not narrow the
    // compare to its own two bytes. LoadIntoReg widens the narrower side with its sign.
    private static DataType CompareType(Val src1, Val src2)
    {
        var t1 = GetValType(src1);
        var t2 = GetValType(src2);
        return t2.SizeOf() > t1.SizeOf() ? t2 : t1;
    }

    private void EmitCompare(Val src1, Val src2, DataType type)
    {
        LoadIntoReg(src1, "R24", type);
        if (src2 is Constant c)
        {
            var val = c.Value;
            if (type.SizeOf() == 4)
            {
                Emit("LDI", "R18", $"{val & 0xFF}");
                Emit("LDI", "R19", $"{(val >> 8) & 0xFF}");
                Emit("LDI", "R20", $"{(val >> 16) & 0xFF}");
                Emit("LDI", "R21", $"{(val >> 24) & 0xFF}");
                Emit("CP",  "R24", "R18");
                Emit("CPC", "R25", "R19");
                Emit("CPC", "R22", "R20");
                Emit("CPC", "R23", "R21");
            }
            else if (type.SizeOf() == 2)
                Emit16BitCompareConstant(val);
            else
                Emit("CPI", "R24", $"{val & 0xFF}");
        }
        else
        {
            LoadIntoReg(src2, "R18", type);
            Emit("CP", "R24", "R18");
            if (type.SizeOf() == 2) Emit("CPC", "R25", "R19");
            if (type.SizeOf() == 4) { Emit("CPC", "R25", "R19"); Emit("CPC", "R22", "R20"); Emit("CPC", "R23", "R21"); }
        }
    }

    private void EmitCompareOperands(bool is16, bool is32)
    {
        Emit("CP", "R24", "R18");
        if (is16 || is32) Emit("CPC", "R25", "R19");
        if (is32)
        {
            Emit("CPC", "R22", "R20");
            Emit("CPC", "R23", "R21");
        }
    }

    private void EmitBoolWiden(DataType dstType)
    {
        int size = dstType.SizeOf();
        if (size >= 2) Emit("LDI", "R25", "0");
        if (size == 4)
        {
            Emit("LDI", "R22", "0");
            Emit("LDI", "R23", "0");
        }
    }

    // True when either side of a comparison is a float, so it must go through the soft-float
    // runtime. Both sides matter: `0.0 < x` puts the float on the right, and the integer
    // ordering of a float's bits is not the ordering of the values it stands for -- IEEE754
    // negatives compare ABOVE positives as unsigned, so a raw CP/CPC answers backwards.
    private static bool IsFloatCompare(Val src1, Val src2)
        => GetValType(src1) == DataType.FLOAT || GetValType(src2) == DataType.FLOAT;

    // Compare two floats through libgcc's __cmpsf2 and branch on the result. `cond` is the
    // relation being tested (lt/le/gt/ge/eq/ne), not an AVR mnemonic: the answer arrives as
    // a value in R24 (0xFF less, 0x00 equal, 0x01 greater), so the branch is chosen from
    // that byte rather than from the flags an integer compare would have set.
    private void EmitFloatCompareJump(Val src1, Val src2, string cond, string target)
    {
        // GCC AVR float ABI: arg0 in R25:R22, arg1 in R21:R18. Load arg0 first, then arg1
        // straight into its own slot. Only an arg1 that needs converting from an integer has
        // to travel through R22:R25, and then arg0 is parked on the stack across it.
        LoadFloatIntoRegs(src1);
        if (!TryLoadFloatIntoArg1(src2))
        {
            Emit("PUSH", "R25");
            Emit("PUSH", "R24");
            Emit("PUSH", "R23");
            Emit("PUSH", "R22");
            LoadFloatIntoRegs(src2);
            Emit("MOV", "R18", "R22");
            Emit("MOV", "R19", "R23");
            Emit("MOV", "R20", "R24");
            Emit("MOV", "R21", "R25");
            Emit("POP", "R22");
            Emit("POP", "R23");
            Emit("POP", "R24");
            Emit("POP", "R25");
        }
        // __gtsf2/__gesf2 for the two operators whose NaN answer __cmpsf2 gets wrong --
        // see the identical note next to the boolean-value float compare above.
        EmitFloatRuntimeCall(cond is "gt" or "ge" ? (cond == "gt" ? "__gtsf2" : "__gesf2") : "__cmpsf2");
        switch (cond)
        {
            case "eq": Emit("CPI", "R24", "0x00"); EmitBranch("BREQ", target); break;
            case "ne": Emit("CPI", "R24", "0x00"); EmitBranch("BRNE", target); break;
            case "lt": Emit("CPI", "R24", "0xFF"); EmitBranch("BREQ", target); break;
            case "ge": Emit("CPI", "R24", "0xFF"); EmitBranch("BRNE", target); break;
            case "gt": Emit("CPI", "R24", "0x01"); EmitBranch("BREQ", target); break;
            case "le": Emit("CPI", "R24", "0x01"); EmitBranch("BRNE", target); break;
            default: throw Unsupported($"the AVR backend has no float comparison '{cond}'");
        }
    }

    private void CompileCompareJump(Val src1, Val src2, string branch, string target)
    {
        if (IsFloatCompare(src1, src2))
        {
            string cond = branch switch
            {
                "BRGE" or "BRSH" => "ge",
                "BRLT" or "BRLO" => "lt",
                "BREQ"           => "eq",
                "BRNE"           => "ne",
                _                => "ge",
            };
            EmitFloatCompareJump(src1, src2, cond, target);
            return;
        }
        EmitCompare(src1, src2, CompareType(src1, src2));
        EmitBranch(branch, target);
    }

    private void CompileLessOrEqual(JumpIfLessOrEqual jle)
    {
        if (IsFloatCompare(jle.Src1, jle.Src2))
        {
            EmitFloatCompareJump(jle.Src1, jle.Src2, "le", jle.Target);
            return;
        }

        var type = CompareType(jle.Src1, jle.Src2);
        bool signed = IsSignedComparison(jle.Src1, jle.Src2);
        string brLo = signed ? "BRLT" : "BRLO";

        // val <= const  ≡  val < (const+1): saves one EmitBranch (2 instructions).
        if (jle.Src2 is Constant cLE)
        {
            int maxVal = type.SizeOf() == 2 ? (signed ? 0x7FFF : 0xFFFF)
                       : type.SizeOf() == 4 ? int.MaxValue
                       : (signed ? 0x7F : 0xFF);
            if (cLE.Value < maxVal)
            {
                int cmpVal = cLE.Value + 1;
                LoadIntoReg(jle.Src1, "R24", type);
                if (type.SizeOf() == 4)
                {
                    Emit("LDI", "R18", $"{cmpVal & 0xFF}");
                    Emit("LDI", "R19", $"{(cmpVal >> 8) & 0xFF}");
                    Emit("LDI", "R20", $"{(cmpVal >> 16) & 0xFF}");
                    Emit("LDI", "R21", $"{(cmpVal >> 24) & 0xFF}");
                    Emit("CP",  "R24", "R18");
                    Emit("CPC", "R25", "R19");
                    Emit("CPC", "R22", "R20");
                    Emit("CPC", "R23", "R21");
                }
                else if (type.SizeOf() == 2)
                    Emit16BitCompareConstant(cmpVal);
                else
                    Emit("CPI", "R24", $"{cmpVal & 0xFF}");
                EmitBranch(brLo, jle.Target);
                return;
            }
        }

        EmitCompare(jle.Src1, jle.Src2, type);
        EmitBranch(brLo, jle.Target);
        EmitBranch("BREQ", jle.Target);
    }

    private void CompileGreaterThan(JumpIfGreaterThan jgt)
    {
        if (IsFloatCompare(jgt.Src1, jgt.Src2))
        {
            EmitFloatCompareJump(jgt.Src1, jgt.Src2, "gt", jgt.Target);
            return;
        }

        var type = CompareType(jgt.Src1, jgt.Src2);
        bool signed = IsSignedComparison(jgt.Src1, jgt.Src2);
        LoadIntoReg(jgt.Src1, "R24", type);

        if (jgt.Src2 is Constant c)
        {
            int val = c.Value;
            if (type.SizeOf() == 4)
            {
                // Emitting nothing means "no value of this type can exceed the threshold",
                // and that is only true at the maximum of the TYPE. int.MaxValue is the
                // largest SIGNED 32-bit value; an unsigned one reaches twice as far, so
                // asking int.MaxValue dropped the comparison over half the uint32 range.
                // The 8- and 16-bit forms below get this right because 0xFF and 0xFFFF are
                // values an int can hold: 32 is the width where the type outgrows it.
                bool atTypeMax = signed ? val == int.MaxValue : (uint)val == uint.MaxValue;
                if (!atTypeMax)
                {
                    // The emitted bytes are the low 32 bits of the threshold plus one, and
                    // those are the same whether val is read as signed or unsigned.
                    long cmpVal = (long)val + 1;
                    Emit("LDI", "R18", $"{cmpVal & 0xFF}");
                    Emit("LDI", "R19", $"{(cmpVal >> 8) & 0xFF}");
                    Emit("LDI", "R20", $"{(cmpVal >> 16) & 0xFF}");
                    Emit("LDI", "R21", $"{(cmpVal >> 24) & 0xFF}");
                    Emit("CP",  "R24", "R18");
                    Emit("CPC", "R25", "R19");
                    Emit("CPC", "R22", "R20");
                    Emit("CPC", "R23", "R21");
                    EmitBranch(signed ? "BRGE" : "BRSH", jgt.Target);
                }
                return;
            }
            int maxVal = type.SizeOf() == 2 ? (signed ? 0x7FFF : 0xFFFF) : (signed ? 0x7F : 0xFF);
            if (val < maxVal)
            {
                int cmpVal = val + 1;
                if (type.SizeOf() == 2)
                    Emit16BitCompareConstant(cmpVal);
                else
                    Emit("CPI", "R24", $"{cmpVal & 0xFF}");

                EmitBranch(signed ? "BRGE" : "BRSH", jgt.Target);
            }

            return; // a > max is always false
        }

        LoadIntoReg(jgt.Src2, "R18", type);
        Emit("CP", "R24", "R18");
        if (type.SizeOf() == 2) Emit("CPC", "R25", "R19");
        if (type.SizeOf() == 4) { Emit("CPC", "R25", "R19"); Emit("CPC", "R22", "R20"); Emit("CPC", "R23", "R21"); }
        var skip = MakeLabel("L_BRHI_SKIP");
        Emit("BREQ", skip);
        EmitBranch(signed ? "BRGE" : "BRSH", jgt.Target);
        EmitLabel(skip);
    }

    // Iteration count and counter width of the calibrated busy loop a delay_ms/delay_us
    // call with a constant argument lowers to, or null when the call is not one (or the
    // delay rounds to nothing). The counter is as narrow as the count allows: each
    // counter register is one SBCI of the loop, so a loop of regs registers costs
    // regs+2 cycles per iteration (SUBI, the SBCI chain and the taken BRNE) and counts
    // to 256^regs. Narrower loops ask for MORE iterations of a SMALLER capacity, so the
    // widths are tried narrowest first and the first one whose count fits wins: a 500 ms
    // sleep at 16 MHz spins 1 600 000 times on 3 registers instead of 1 333 333 on 4.
    private (ulong Loops, int Regs)? ConstDelayLoops(Call call)
    {
        if (call.Args.Count != 1 || call.Args[0] is not Constant k) return null;
        bool ms = call.FunctionName == "_delay_ms_avr" || call.FunctionName.EndsWith("__delay_ms_avr");
        bool us = call.FunctionName == "_delay_us_avr" || call.FunctionName.EndsWith("__delay_us_avr");
        if (!ms && !us) return null;
        ulong perUnit = ms ? cfg.Frequency / 1000 : cfg.Frequency / 1000000;
        ulong cycles = (ulong)k.Value * perUnit;
        for (int regs = 1; regs <= 4; regs++)
        {
            ulong loops = cycles / (ulong)(regs + 2);
            if (loops == 0) return null;
            if (regs == 4 || loops <= (1UL << (8 * regs))) return (loops, regs);
        }
        return null;
    }

    private static string DelaySubName((ulong Loops, int Regs) d) => $"__dly_c{d.Loops}_{d.Regs}";

    // A constant delay is an inline loop of 4*regs+2 bytes (regs x LDI, SUBI, the SBCI
    // chain, BRNE). When the same (count, width) is reached from enough surviving call
    // sites, the loop moves into a shared parameterless subroutine and each site becomes
    // a 4-byte CALL -- the break-even is sites*(4*regs-2) > 4*regs+4 bytes (2 sites at 3
    // or 4 registers, 3 sites at 2, 5 sites at 1), and a delay-heavy driver like the
    // HD44780 LCD has ~80 sites over a handful of distinct counts.
    //
    // Timing: the subroutine runs `loops - 1` iterations, so the 8 cycles of CALL+RET
    // stand in for the regs+2 cycles of the iteration it drops. That leaves the delay a
    // few cycles LONGER than the inline form regardless of the count, never shorter --
    // delay_ms(1) at 16 MHz measures 16 005 cycles outlined against the 16 001 of the
    // inline loop (DelayOutlineTests).
    //
    // Reduced-core parts (avr25 ATtiny) have no CALL, and the RCALL that replaces it only
    // reaches +/-2K words -- not the whole flash of the larger ones. Those parts keep the
    // inline loop; they are 2-8 KB devices that do not run the delay-heavy drivers this pays off on.
    private void EmitConstDelay((ulong Loops, int Regs) d)
    {
        if (d.Loops >= 2 && !IsReducedCore()
            && _delaySiteCensus.GetValueOrDefault(d) * (4 * d.Regs - 2) > 4 * d.Regs + 4)
        {
            _emittedDelaySubs.Add(d);
            Emit("CALL", DelaySubName(d));
            return;
        }

        string label = $"_dly_L{_loopCounter++}";
        for (int b = 0; b < d.Regs; b++)
            Emit("LDI", $"R{18 + b}", $"{(d.Loops >> (8 * b)) & 0xFF}");
        EmitLabel(label);
        Emit("SUBI", "R18", "1");
        for (int b = 1; b < d.Regs; b++)
            Emit("SBCI", $"R{18 + b}", "0");
        Emit("BRNE", label);
    }

    // Shared bodies for the (count, width) pairs EmitConstDelay outlined. Written straight
    // to the output after the peephole, like the exception and GC runtimes: these are
    // hand-sized sequences whose cycle count is the contract, so no optimisation pass may
    // touch them.
    private void EmitDelayRuntime(TextWriter output)
    {
        foreach (var d in _emittedDelaySubs)
        {
            ulong n = d.Loops - 1;
            string label = $"_dly_S{d.Loops}_{d.Regs}";
            output.WriteLine();
            output.WriteLine($"{DelaySubName(d)}:");
            for (int b = 0; b < d.Regs; b++)
                output.WriteLine($"\tLDI\tR{18 + b}, {(n >> (8 * b)) & 0xFF}");
            output.WriteLine($"{label}:");
            output.WriteLine("\tSUBI\tR18, 1");
            for (int b = 1; b < d.Regs; b++)
                output.WriteLine($"\tSBCI\tR{18 + b}, 0");
            output.WriteLine($"\tBRNE\t{label}");
            output.WriteLine("\tRET");
        }
    }

    private void CompileCall(Call call)
    {
        // delay_ms(const) / delay_us(const): a calibrated busy loop of 3-6 cycles per
        // iteration (depending on the counter width the count needs), emitted here
        // instead of calling (or per-site inlining) the _delay_*_avr body. The matching
        // DCE walk skips AddRef for this same const case, so the subroutine is only
        // compiled when a runtime (non-constant) delay call needs it.
        if (ConstDelayLoops(call) is { } delay)
        {
            EmitConstDelay(delay);
            return;
        }
        // Float arguments use R22:R25 (arg0) and R18:R21 (arg1) per float convention.
        // Integer arguments are assigned by size (ArgBaseRegs) so a 32-bit arg gets a 4-register
        // block and does not collide with the previous argument.
        _functionParamSizes.TryGetValue(call.FunctionName, out var ps);
        var argSizes = new List<int>(call.Args.Count);
        for (var k = 0; k < call.Args.Count; k++)
            argSizes.Add(ps != null && k < ps.Count ? ps[k] : GetValType(call.Args[k]).SizeOf());
        // A call into C follows avr-gcc's layout for a 32-bit first argument and 32-bit return.
        bool cAbi = _externSymbols.Contains(call.FunctionName);
        var argLocs = AssignArgLocations(argSizes, out _, cAbi,
            tagIndexes: _functionTagParams.GetValueOrDefault(call.FunctionName));

        // Arguments past R16 go to PyMCU's own SRAM overflow region, which a PyMCU callee reads
        // and a C one knows nothing about: avr-gcc keeps going down to R8 and then uses the
        // stack. Rather than hand C registers nobody loaded, refuse the call.
        if (cAbi && argLocs.Any(l => !l.IsReg))
            throw new Exception(
                $"too many arguments in the call to the C function '{call.FunctionName}': they must " +
                "fit in R16..R25 (about five 16-bit arguments), because arguments beyond that are " +
                "passed in a way C does not read. Pass fewer arguments, or pack them into an array " +
                "and pass a pointer.");

        // Widen a constant/narrow arg to its declared parameter width (e.g. Constant(-1) for an
        // int16 param) instead of the size inferred from the value's magnitude.
        DataType ArgType(int k)
        {
            var t = GetValType(call.Args[k]);
            if (t != DataType.FLOAT
                && _functionParamSizes.TryGetValue(call.FunctionName, out var pSizes) && k < pSizes.Count
                && pSizes[k] >= 2 && t.SizeOf() < pSizes[k])
                t = pSizes[k] == 4 ? DataType.UINT32 : DataType.UINT16;
            return t;
        }

        // Pass 1: spilled args FIRST. Their source values (often temps in R16..R25) must be read
        // before the register-arg loads below overwrite those registers — otherwise a spilled
        // argument computed by a nested call read garbage (it came through as 0).
        for (var k = 0; k < call.Args.Count; k++)
            if (!argLocs[k].IsReg)
                StoreArgToSpill(call.Args[k], argLocs[k].SpillOffset, ArgType(k));

        // Pass 2: register args.
        // Every float is staged through R22:R25, and LoadFloatIntoRegs may CALL __floatsisf,
        // which clobbers R18-R27. Loading args in index order therefore lets a second float
        // overwrite the first (both transit R22:R25) and lets a conversion CALL clobber an
        // already-loaded register argument. Instead: build each float register arg first and
        // stash it on the stack — so all __floatsisf CALLs run while no destination register is
        // live -- then load the integer register args, then pop each float into its ABI window:
        // arg0 lands in R22:R25 (byte0 in R22, the float convention), and a float at k >= 1
        // lands in the four-register window AssignArgLocations assigned it. That window is
        // R18:R21 only when arg0 was itself 4 bytes; a narrower earlier argument leaves the
        // float at R20:R23 (or higher), and hardcoding R18:R21 there delivered the high half
        // to the callee and dropped the low half.
        var stashedFloatArgs = new List<int>();   // arg indices, in push order
        for (var k = 0; k < call.Args.Count; k++)
        {
            if (!argLocs[k].IsReg || ArgType(k) != DataType.FLOAT) continue;
            LoadFloatIntoRegs(call.Args[k]);                 // -> R22:R25 (may CALL __floatsisf)
            Emit("PUSH", "R25"); Emit("PUSH", "R24");
            Emit("PUSH", "R23"); Emit("PUSH", "R22");        // R22 (LSB) ends up on top of stack
            stashedFloatArgs.Add(k);
        }
        for (var k = 0; k < call.Args.Count; k++)
        {
            if (!argLocs[k].IsReg) continue;
            if (ArgType(k) == DataType.FLOAT) continue;       // floats handled via stash above
            LoadIntoReg(call.Args[k], argLocs[k].Reg, ArgType(k));
        }
        // Pop in reverse push order so each float lands in its registers without clobbering ints.
        for (var i = stashedFloatArgs.Count - 1; i >= 0; i--)
        {
            int fk = stashedFloatArgs[i];
            if (fk == 0)
            { Emit("POP", "R22"); Emit("POP", "R23"); Emit("POP", "R24"); Emit("POP", "R25"); }
            else
            {
                int fbase = int.Parse(argLocs[fk].Reg[1..]);
                Emit("POP", $"R{fbase}");     Emit("POP", $"R{fbase + 1}");
                Emit("POP", $"R{fbase + 2}"); Emit("POP", $"R{fbase + 3}");
            }
        }

        _clobberingCallTargets.Add(call.FunctionName);
        Emit("CALL", call.FunctionName);
        var dstType = GetValType(call.Dst);
        if (dstType == DataType.FLOAT)
            StoreFloatFromRegs(call.Dst);
        else
            // avr-gcc returns a 32-bit value in R22..R25 (byte0 in R22); PyMCU's own convention
            // reads byte0 from R24 and bytes 2-3 from R22:R23. Reading a C uint32_t that way
            // swapped its halves.
            StoreRegInto(cAbi && dstType.SizeOf() == 4 ? "R22" : "R24", call.Dst, dstType);
        // RFC 0009: a call to a runtime-Optional function also receives the
        // union-member byte, placed by the callee in the register after the
        // payload in the return run. The callee's declared ReturnType, not
        // GetValType(call.Dst), decides which register that is: a call whose
        // payload is discarded (Dst NoneVal -- `if f() is None` binds only the
        // tag) would otherwise read the byte out of the wrong register.
        if (call.TagDst != null)
        {
            var calleeType = _functionReturnTypes.TryGetValue(call.FunctionName, out var rt)
                ? rt
                : dstType;
            StoreRegInto(TagReturnReg(calleeType), call.TagDst, DataType.UINT8);
        }
    }

    // Indirect call through a function pointer (ICALL Z on AVR).
    // FuncAddr must be a FUNCREF-typed variable or a FunctionRef Val.
    // The function address is loaded into Z (R30:R31) and ICALL is emitted.
    private void CompileIndirectCall(IndirectCall call)
    {
        // Set up arguments into standard registers (same ABI as direct Call): size-based base
        // assignment so a 32-bit argument occupies a 4-register block without colliding.
        var argRegs = ArgBaseRegs(call.Args.Select(a => GetValType(a).SizeOf()).ToList());
        for (var k = 0; k < call.Args.Count && k < argRegs.Count; k++)
        {
            var argType = GetValType(call.Args[k]);
            LoadIntoReg(call.Args[k], argRegs[k], argType);
            // A function pointer carries no parameter-width info, so a 1-byte value passed to a
            // wider (uint16/int16) parameter would otherwise leave the slot's high byte as garbage.
            // ArgBaseRegs reserves a 2-register slot per argument, so extend the high byte here
            // (sign for signed values, zero otherwise). uint8->uint8 just sets a harmless R25=0.
            if (argType.SizeOf() == 1)
            {
                var hi = GetHighReg(argRegs[k]);
                Emit("CLR", hi);
                if (IsSignedType(argType))
                {
                    Emit("SBRC", argRegs[k], "7");   // if value's sign bit set,
                    Emit("COM", hi);                  // make high byte 0xFF
                }
            }
        }

        // Load function address into Z register (R30:R31).
        LoadIntoReg(call.FuncAddr, "R30", DataType.UINT16);

        Emit("ICALL");

        var dstType = GetValType(call.Dst);
        StoreRegInto("R24", call.Dst, dstType);
    }

    // -------------------------------------------------------------------------
    // Virtual dispatch (flash vtable + ICALL Z)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Emit code for a VirtualCall that survived the devirtualization pass.
    ///
    /// Object layout: self is a SRAM struct whose first 2 bytes (vptr lo/hi) point
    /// to the class's flash-resident vtable.
    ///
    ///   LDD  R30, Y+&lt;self_lo&gt;      ; vptr lo
    ///   LDD  R31, Y+&lt;self_lo&gt;+1   ; vptr hi (vptr is a 2-byte flash address)
    ///   SUBI R30, lo8(-&lt;slot*2&gt;)  ; advance by slot index × 2
    ///   SBCI R31, hi8(-&lt;slot*2&gt;)
    ///   LPM  R0,  Z+               ; target function address lo (byte)
    ///   LPM  R31, Z                ; target function address hi (byte)
    ///   MOV  R30, R0
    ///   ;; load args into R24, R22, R20, R18 per ABI
    ///   ICALL
    /// </summary>
    private void CompileVirtualCall(VirtualCall vc)
    {
        // Load self pointer into Z (vptr is the first 2 bytes of the object in SRAM).
        string selfName = AsmSymbol(vc.Self.Name);
        if (_stackLayout.TryGetValue(selfName, out int selfOffset))
        {
            EmitSlotLoad("R30", selfOffset);
            EmitSlotLoad("R31", selfOffset + 1);
        }
        else
        {
            // Register-allocated: load address via MOVW / STS fallback.
            Emit("LDI", "R30", $"lo8({selfName})");
            Emit("LDI", "R31", $"hi8({selfName})");
        }

        // Read vptr (first 2 SRAM bytes of self) into Z.
        Emit("LD",  "R30", "Z+");
        Emit("LD",  "R31", "Z");
        Emit("SBIW", "R30", "2");   // undo the +2 from the Z+ above

        // Advance Z by slotIndex * 2.
        int slotOffset = vc.SlotIndex * 2;
        if (slotOffset > 0)
        {
            Emit("SUBI", "R30", $"lo8(-{slotOffset})");
            Emit("SBCI", "R31", $"hi8(-{slotOffset})");
        }

        // LPM: read 16-bit function address from flash (Z points to vtable slot).
        Emit("LPM", "R0",  "Z+");
        Emit("LPM", "R31", "Z");
        Emit("MOV", "R30", "R0");

        // Load self as arg 0, then the remaining arguments (size-based base assignment).
        var allArgs = new List<Val> { vc.Self };
        allArgs.AddRange(vc.Args);
        var argRegs = ArgBaseRegs(allArgs.Select(a => GetValType(a).SizeOf()).ToList());
        for (int k = 0; k < allArgs.Count && k < argRegs.Count; k++)
        {
            var argType = GetValType(allArgs[k]);
            LoadIntoReg(allArgs[k], argRegs[k], argType);
        }

        Emit("ICALL");

        var dstType = GetValType(vc.Dst);
        if (dstType == DataType.FLOAT)
            StoreFloatFromRegs(vc.Dst);
        else
            StoreRegInto("R24", vc.Dst, dstType);
    }

    /// <summary>
    /// Emit flash-resident vtables for classes in <c>program.Vtables</c>.
    /// Each vtable is a sequence of .word entries in PROGMEM; each .word holds
    /// the byte address of the implementing function.
    ///
    /// Called only when VirtualCall nodes survived the devirtualization pass —
    /// emits nothing (zero flash overhead) for ordinary programs.
    /// </summary>
    private void EmitVtables(ProgramIR program)
    {
        if (program.Vtables == null || program.Vtables.Count == 0) return;

        EmitRaw(".section .rodata");
        foreach (var vt in program.Vtables)
        {
            EmitRaw("");
            EmitLabel($"{vt.ClassName}__vtable");
            foreach (var entry in vt.Entries)
                EmitRaw($"    .word {entry.DefiningClass}_{entry.MethodName}");
        }
        EmitRaw(".section .text");
        EmitRaw("");
    }

    private void CompileCopy(Copy cp)
    {
        var srcType = GetValType(cp.Src);
        var dstType = GetValType(cp.Dst);
        if (srcType == DataType.FLOAT && dstType != DataType.FLOAT)
        {
            // Float → integer: load float into R22:R25, the fix helper converts (R22=LSB).
            LoadFloatIntoRegs(cp.Src);
            EmitFloatToIntCall(dstType);
            Emit("MOVW", "R18", "R24");
            Emit("MOVW", "R24", "R22");
            Emit("MOVW", "R22", "R18");
            StoreRegInto("R24", cp.Dst, dstType);
            return;
        }
        if (srcType == DataType.FLOAT || dstType == DataType.FLOAT)
        {
            LoadFloatIntoRegs(cp.Src);
            StoreFloatFromRegs(cp.Dst);
            return;
        }
        // A constant zero goes straight to the destination through R1 -- no
        // LDI pair to load a value the ABI already keeps in a register.
        if (cp.Src is Constant { Value: 0 })
        {
            StoreZeroInto(cp.Dst, dstType);
            return;
        }
        // When src is a typeless constant, use the destination's declared type
        // to ensure e.g. `i: uint16 = 0` initialises both bytes.
        var loadType = cp.Src is Constant ? dstType : dstType;
        LoadIntoReg(cp.Src, "R24", loadType);
        StoreRegInto("R24", cp.Dst, dstType);
    }

    private void CompileLoadIndirect(LoadIndirect li)
    {
        LoadIntoReg(li.SrcPtr, "R26", DataType.UINT16);
        // Access width is the pointer's element type when known (li.Elem); fall back to
        // the destination's type for legacy IR that left it UINT8. The destination may be
        // collapsed to a narrower view by the optimizer — the pointer decides the width.
        DataType accessType = li.Elem != DataType.UINT8 ? li.Elem : GetValType(li.Dst);
        int accessSize = accessType.SizeOf();
        if (accessSize == 4)
        {
            Emit("LD", "R24", "X+");
            Emit("LD", "R25", "X+");
            Emit("LD", "R22", "X+");
            Emit("LD", "R23", "X");
        }
        else if (accessSize == 2)
        {
            Emit("LD", "R24", "X+");
            Emit("LD", "R25", "X");
        }
        else Emit("LD", "R24", "X");
        StoreRegInto("R24", li.Dst, accessType);
    }

    private void CompileStoreIndirect(StoreIndirect si)
    {
        LoadIntoReg(si.DstPtr, "R26", DataType.UINT16);
        // Access width is the pointer's element type when known (si.Elem); fall back to
        // the source value's type for legacy IR that left it UINT8. The source may have
        // been collapsed to a raw constant by copy-forwarding, and a constant's type is
        // its magnitude — storing `0x12` through a ptr[uint16] must still write 2 bytes.
        DataType accessType = si.Elem != DataType.UINT8 ? si.Elem : GetValType(si.Src);
        // A float CONSTANT through a float pointer has no LoadIntoReg arm -- it fell
        // through to name lookup, found no variable, and stored the stale register
        // contents (a float field write through a slot pointer wrote 0.0). The float
        // register layout holds b0..b3 in R22..R25, so the stores walk those instead
        // of the uint32 layout's R24,R25,R22,R23.
        if (si.Src is FloatConstant && accessType == DataType.FLOAT)
        {
            LoadFloatIntoRegs(si.Src);
            Emit("ST", "X+", "R22");
            Emit("ST", "X+", "R23");
            Emit("ST", "X+", "R24");
            Emit("ST", "X",  "R25");
            return;
        }
        LoadIntoReg(si.Src, "R24", accessType);
        int accessSize = accessType.SizeOf();
        if (accessSize == 4)
        {
            Emit("ST", "X+", "R24");
            Emit("ST", "X+", "R25");
            Emit("ST", "X+", "R22");
            Emit("ST", "X",  "R23");
        }
        else if (accessSize == 2)
        {
            Emit("ST", "X+", "R24");
            Emit("ST", "X",  "R25");
        }
        else Emit("ST", "X", "R24");
    }

    private void CompileBitcast(Bitcast bc)
    {
        var srcType = GetValType(bc.Src);
        var dstType = GetValType(bc.Dst);
        bool srcIsFloat = srcType == DataType.FLOAT;
        bool dstIsFloat = dstType == DataType.FLOAT;

        if (srcIsFloat && !dstIsFloat)
        {
            // float → intN: float reg layout: R22=b0, R23=b1, R24=b2, R25=b3
            // uint32 reg layout:              R24=b0, R25=b1, R22=b2, R23=b3
            LoadFloatIntoRegs(bc.Src);
            Emit("PUSH", "R24");        // save b2
            Emit("PUSH", "R25");        // save b3
            Emit("MOV", "R24", "R22"); // R24 = b0
            Emit("MOV", "R25", "R23"); // R25 = b1
            Emit("POP", "R23");        // R23 = b3
            Emit("POP", "R22");        // R22 = b2
            StoreRegInto("R24", bc.Dst, dstType);
        }
        else if (!srcIsFloat && dstIsFloat)
        {
            // intN → float: always treat source as 32-bit (float is 4 bytes).
            // GetValType(Constant) only returns UINT8/UINT16; force UINT32 so all
            // 4 bytes of the constant are loaded into R24:R25:R22:R23.
            // uint32 reg layout: R24=b0, R25=b1, R22=b2, R23=b3
            // float reg layout:  R22=b0, R23=b1, R24=b2, R25=b3
            LoadIntoReg(bc.Src, "R24", DataType.UINT32);
            Emit("PUSH", "R22");        // save b2
            Emit("PUSH", "R23");        // save b3
            Emit("MOV", "R22", "R24"); // R22 = b0
            Emit("MOV", "R23", "R25"); // R23 = b1
            Emit("POP", "R25");        // R25 = b3
            Emit("POP", "R24");        // R24 = b2
            StoreFloatFromRegs(bc.Dst);
        }
        else
        {
            // No float involved: same byte layout, just type reinterpretation
            CompileCopy(new Copy(bc.Src, bc.Dst));
        }
    }

    // Unary ops on a float. The integer path is wrong twice over here: it loads through the
    // integer register layout (R24 low) instead of the GCC float one (R22 low), and negation
    // in IEEE754 is the sign bit alone, not a two's-complement carry chain -- `-2.25` came out
    // as whatever the previous float had left in the registers.
    private void CompileFloatUnary(Unary u)
    {
        switch (u.Op)
        {
            case IrUnOp.Neg:
                LoadFloatIntoRegs(u.Src);
                Emit("LDI", "R18", "0x80");
                Emit("EOR", "R25", "R18");     // R25 is the MSB, so bit 7 is the sign
                StoreFloatFromRegs(u.Dst);
                return;
            case IrUnOp.Not:
            {
                // `not x` is true when x is zero -- and -0.0 IS zero, so the sign bit is
                // masked off before folding the bytes together.
                LoadFloatIntoRegs(u.Src);
                Emit("ANDI", "R25", "0x7F");
                Emit("OR", "R22", "R23");
                Emit("OR", "R22", "R24");
                Emit("OR", "R22", "R25");
                var lTrue = MakeLabel("L_FNOT_TRUE");
                var lDone = MakeLabel("L_FNOT_DONE");
                Emit("BREQ", lTrue);
                Emit("LDI", "R24", "0");
                Emit("RJMP", lDone);
                EmitLabel(lTrue);
                Emit("LDI", "R24", "1");
                EmitLabel(lDone);
                StoreRegInto("R24", u.Dst, DataType.UINT8);
                return;
            }
            default:
                throw Unsupported($"unary {u.Op} is not defined for a float value");
        }
    }

    private void CompileUnary(Unary u)
    {
        DataType type = GetValType(u.Dst);
        if (type == DataType.FLOAT || GetValType(u.Src) == DataType.FLOAT)
        {
            CompileFloatUnary(u);
            return;
        }

        LoadIntoReg(u.Src, "R24", type);
        bool is16 = type.SizeOf() == 2;
        bool is32 = type.SizeOf() == 4;

        switch (u.Op)
        {
            case IrUnOp.Neg:
                // Two's-complement negation using the NEG/COM/SBCI carry-chain.
                // NEG R24 sets C = (R24_original != 0).
                // Each subsequent byte: COM Rn ; SBCI Rn, 255
                //   computes ~Rn + 1 - C, which is the correct borrow-propagated byte.
                // avr-gcc emits the identical sequence for all widths.
                Emit("NEG", "R24");
                if (is16 || is32)
                {
                    Emit("COM", "R25");
                    Emit("SBCI", "R25", "255");
                }
                if (is32)
                {
                    Emit("COM", "R22");
                    Emit("SBCI", "R22", "255");
                    Emit("COM", "R23");
                    Emit("SBCI", "R23", "255");
                }
                break;
            case IrUnOp.BitNot:
                Emit("COM", "R24");
                if (is16 || is32) Emit("COM", "R25");
                if (is32) { Emit("COM", "R22"); Emit("COM", "R23"); }
                break;
            case IrUnOp.Not:
            {
                // `not` tests the truthiness of the OPERAND, which may be wider than the bool
                // result (e.g. `not int32`). Reload the source at its own width and OR every byte
                // together so a value with a zero low byte but non-zero high bytes is still truthy.
                var srcType = GetValType(u.Src);
                int srcSize = srcType.SizeOf();
                LoadIntoReg(u.Src, "R24", srcType);
                var lTrue = MakeLabel("L_NOT_TRUE");
                var lDone = MakeLabel("L_NOT_DONE");
                if (srcSize >= 2) Emit("OR", "R24", "R25");
                if (srcSize == 4) { Emit("OR", "R24", "R22"); Emit("OR", "R24", "R23"); }
                Emit("TST", "R24");
                EmitBranch("BREQ", lTrue);
                Emit("CLR", "R24");
                Emit("RJMP", lDone);
                EmitLabel(lTrue);
                Emit("LDI", "R24", "1");
                EmitLabel(lDone);
                // Result is a 0/1 byte; zero any high bytes the destination width requires.
                if (is16 || is32) Emit("CLR", "R25");
                if (is32) { Emit("CLR", "R22"); Emit("CLR", "R23"); }
                break;
            }
        }

        StoreRegInto("R24", u.Dst, type);
    }

    // Destination-targeted in-place codegen for 8-bit Add/Sub/And/Or/Xor where the result
    // lives directly in dst's home register. This removes the codegen's "stage through R24,
    // store home" round-trip: for `x = x + y` with x in a home register it collapses to a
    // single `ADD Rx, Ry` (vs MOV/op/MOV). Returns false — emitting nothing — whenever the
    // AVR register classes or operand shapes don't permit the in-place form, so the caller
    // falls back to the existing staged path. Validation is done up front; emission only
    // happens once the whole op is known to be feasible.
    private bool TryCompileBinaryInPlace(Binary b)
    {
        DataType type = GetValType(b.Dst);
        if (type is not (DataType.UINT8 or DataType.INT8
                         or DataType.UINT16 or DataType.INT16)) return false;
        int size = type.SizeOf();   // 1 or 2
        if (b.Op is not (IrBinOp.Add or IrBinOp.Sub or IrBinOp.BitAnd
                         or IrBinOp.BitOr or IrBinOp.BitXor)) return false;

        // dst must be register-resident; an SRAM dst gains nothing from in-place codegen.
        string? rd = OperandHomeReg(b.Dst);
        if (rd is null) return false;
        bool rdUpper = int.Parse(rd[1..]) >= 16;   // R16-R31 accept LDI/SUBI/ANDI/ORI

        // src1 must reach rd via MOV/LDD (any register) — not LDI, which is illegal for the
        // low half. So only a same-width Variable/Temporary qualifies (constants/addresses out).
        if (b.Src1 is not (Variable or Temporary)) return false;
        if (GetValType(b.Src1).SizeOf() != size) return false;

        string? rs1 = OperandHomeReg(b.Src1);
        string? rs2 = OperandHomeReg(b.Src2);

        // Restrict to the augmented form (dst == src1, i.e. src1 already in rd). For
        // dst != src1 the staged path leaves the result in R24 where the next op can reuse
        // it, so an in-place `MOV rd,src1; OP rd,...` tends to merely move the extra MOV
        // rather than remove it. The augmented case is the unambiguous win: the staged path
        // is always MOV/op/MOV, the in-place form collapses it to a single op on rd.
        // (Measured 2026-06-14: relaxing this to dst != src1 regressed the example suite by
        // ~100 bytes — the store-back MOV reappears as reload MOVs in chained expressions.)
        if (rs1 != rd) return false;

        // src1 already lives in rd, so no load clobbers it; src2 in rd just means `x op x`.

        string mnem = b.Op switch
        {
            IrBinOp.Add    => "ADD",
            IrBinOp.Sub    => "SUB",
            IrBinOp.BitAnd => "AND",
            IrBinOp.BitOr  => "OR",
            IrBinOp.BitXor => "EOR",
            _              => "",
        };

        // --- Constant src2: must fit an immediate/inc-dec form valid for rd's class. ---
        if (b.Src2 is Constant c)
        {
            // 16-bit immediates need SUBI/SBCI on an R16-R31 pair; register-pair homes here
            // are always R4-R15 (the temporary pool is 8-bit), so fall back for 16-bit consts.
            if (size != 1) return false;
            if (b.Op is IrBinOp.BitXor) return false;     // no immediate EOR form
            int v = c.Value & 0xFF;
            string? emit = b.Op switch
            {
                IrBinOp.Add when v == 1   => "INC",
                IrBinOp.Add when v == 0xFF => "DEC",
                IrBinOp.Sub when v == 1   => "DEC",
                IrBinOp.Sub when v == 0xFF => "INC",
                _ => null,
            };
            if (emit is null && !rdUpper) return false;   // immediate form needs R16-R31

            LoadIntoReg(b.Src1, rd, type);
            if (emit is not null) Emit(emit, rd);
            else switch (b.Op)
            {
                case IrBinOp.Add:    Emit("SUBI", rd, $"{(byte)(-v)}"); break;
                case IrBinOp.Sub:    Emit("SUBI", rd, $"{v}"); break;
                case IrBinOp.BitAnd: Emit("ANDI", rd, $"{v}"); break;
                case IrBinOp.BitOr:  Emit("ORI",  rd, $"{v}"); break;
            }
            return true;
        }

        // --- Register/SRAM src2: byte-wise OP rd, <reg>. ---
        if (b.Src2 is (Variable or Temporary) && GetValType(b.Src2).SizeOf() == size)
        {
            LoadIntoReg(b.Src1, rd, type);
            string s2 = rs2 ?? "R18";
            if (rs2 is null) LoadIntoReg(b.Src2, "R18", type);
            Emit(mnem, rd, s2);
            if (size == 2)
            {
                // High byte carries the borrow/carry for Add/Sub (ADC/SBC).
                string highMnem = b.Op switch
                {
                    IrBinOp.Add => "ADC",
                    IrBinOp.Sub => "SBC",
                    _           => mnem,   // AND/OR/EOR are byte-independent
                };
                Emit(highMnem, GetHighReg(rd), GetHighReg(s2));
            }
            return true;
        }

        return false;
    }

    // The operand size the Div/Mod lowering runs at: src1 may be wider than dst
    // (e.g. uint16 // 10 -> uint8 reads the full 16-bit dividend), so the routine is
    // chosen from the wider of the two. Mirrors the opType computed in CompileBinary.
    private DataType DivModOpType(Binary b)
    {
        var s1 = GetValType(b.Src1);
        var d = GetValType(b.Dst);
        return s1.SizeOf() > d.SizeOf() ? s1 : d;
    }

    // Finds same-operand divide/modulo pairs in a single basic block and records the
    // fusion. Only unsigned 16-bit (the __div16 contract: quotient in R24:R25, remainder
    // in R26:R27) is fused. The pair is valid only when, between the two ops, neither the
    // dividend nor the divisor is rewritten and the second op's destination is never read
    // or written (its result is materialized early, at the primary) — and no control flow
    // intervenes, so the two run as one straight line. Mirror images (v % k before v // k
    // and v // k before v % k) are both handled.
    private void DetectDivModFusions(Function func)
    {
        _divModFuse.Clear();
        _divModSkip.Clear();
        var body = func.Body;

        bool Fusable(Binary x) =>
            x.Op is IrBinOp.Mod or IrBinOp.Div or IrBinOp.FloorDiv
            && DivModOpType(x).SizeOf() is 1 or 2   // __div8 and __div16 both yield quot+rem
            && !IsSignedComparison(x.Src1, x.Src2); // signed floor div/mod has its own routines
        static bool IsMod(IrBinOp op) => op is IrBinOp.Mod;
        static bool IsDiv(IrBinOp op) => op is IrBinOp.Div or IrBinOp.FloorDiv;

        for (int i = 0; i < body.Count; i++)
        {
            if (body[i] is not Binary p || !Fusable(p)) continue;
            if (_divModSkip.Contains(p)) continue;            // already a prior pair's secondary

            for (int j = i + 1; j < body.Count; j++)
            {
                var inst = body[j];

                if (inst is Binary s && Fusable(s)
                    && ((IsMod(p.Op) && IsDiv(s.Op)) || (IsDiv(p.Op) && IsMod(s.Op)))
                    && Equals(s.Src1, p.Src1) && Equals(s.Src2, p.Src2)
                    && !Equals(p.Dst, s.Dst)
                    // Two DIFFERENT IR values can share one register: the allocator gives a
                    // temporary a home another temporary already has when their live ranges do
                    // not overlap. A fused divmod writes both destinations from one routine, so
                    // if they share a register the second store clobbers the first and BOTH
                    // reads answer the remainder. Comparing the IR values cannot see that; the
                    // allocation is already available here, so compare the homes too.
                    && !SameRegisterHome(p.Dst, s.Dst))
                {
                    // Verify the second op's destination is untouched in the window; its
                    // value is stored at the primary, so a read/write between would diverge.
                    bool clean = true;
                    for (int k = i + 1; k < j && clean; k++)
                        if (TouchesVal(body[k], s.Dst, read: true)
                            || TouchesVal(body[k], s.Dst, read: false))
                            clean = false;
                    if (clean)
                    {
                        var (quot, rem) = IsMod(p.Op) ? (s.Dst, p.Dst) : (p.Dst, s.Dst);
                        _divModFuse[p] = (quot, rem);
                        _divModSkip.Add(s);
                    }
                    break;   // this primary is resolved (paired, or a blocking divmod hit)
                }

                // Only a constrained set of side-effect-free, control-flow-free instructions
                // may sit between the pair, and none may rewrite the dividend or divisor.
                if (!IsFusionTransparent(inst)
                    || TouchesVal(inst, p.Src1, read: false)
                    || TouchesVal(inst, p.Src2, read: false))
                    break;
            }
        }
    }

    // Instructions allowed between a fused divmod pair: pure data ops with no control flow
    // and no opaque memory/register clobber. A CALL, jump, label, return, indirect store,
    // or anything unrecognised ends the search (conservative).
    private static bool IsFusionTransparent(Instruction inst) => inst switch
    {
        // DebugLine is a source-line marker with no register/memory/control effect; it sits
        // between two statements (e.g. `hi = x // k` and `lo = x % k`) and must be skipped so
        // the divmod pair is still recognized — otherwise the fusion only fired for same-
        // statement pairs like the divmod() builtin.
        DebugLine => true,
        Binary or Unary or Copy or Bitcast or ArrayStore or ArrayLoad or ArrayLoadFlash
            or BytearrayLoad or FlashLoadPtr or BitCheck => true,
        _ => false,
    };

    // Conservative read/write test for the scalar Val v. Writes: the instruction's
    // destination/target equals v. Reads: v appears as a source operand. ArrayStore
    // writes array memory (never a scalar Val), so it only reads. Unhandled cases fall
    // through to false here because IsFusionTransparent already gates the instruction set.
    private static bool TouchesVal(Instruction inst, Val v, bool read)
    {
        if (read)
            return inst switch
            {
                Binary x => Equals(x.Src1, v) || Equals(x.Src2, v),
                Unary x => Equals(x.Src, v),
                Copy x => Equals(x.Src, v),
                Bitcast x => Equals(x.Src, v),
                ArrayStore x => Equals(x.Index, v) || Equals(x.Src, v),
                ArrayLoad x => Equals(x.Index, v),
                ArrayLoadFlash x => Equals(x.Index, v),
                BytearrayLoad x => Equals(x.Index, v),
                FlashLoadPtr x => Equals(x.Ptr, v) || Equals(x.Index, v),
                BitCheck x => Equals(x.Source, v),
                _ => false,
            };
        return inst switch
        {
            Binary x => Equals(x.Dst, v),
            Unary x => Equals(x.Dst, v),
            Copy x => Equals(x.Dst, v),
            Bitcast x => Equals(x.Dst, v),
            ArrayLoad x => Equals(x.Dst, v),
            ArrayLoadFlash x => Equals(x.Dst, v),
            BytearrayLoad x => Equals(x.Dst, v),
            FlashLoadPtr x => Equals(x.Dst, v),
            BitCheck x => Equals(x.Dst, v),
            _ => false,
        };
    }

    // Emits one division for a fused divide/modulo pair and stores both results.
    // 16-bit (__div16): quotient in R24:R25, remainder in R26:R27 — stash the remainder in
    // R21:R20 (the divisor R18:R19 is dead) so storing the quotient (which may use X=R26:R27)
    // cannot clobber it. 8-bit (__div8): quotient in R24, remainder in R25 — stash the
    // remainder in R19 (divisor hi byte, unused for 8-bit) before storing the quotient.

    /// <summary>
    /// True when two values were allocated the same register. Only meaningful after
    /// AvrLinearScan has run, which it has by the time the fusion detectors are called.
    /// </summary>
    private bool SameRegisterHome(Val a, Val b)
    {
        static string NameOf(Val v) => v switch
        {
            Variable var1 => var1.Name,
            Temporary tmp1 => tmp1.Name,
            _ => "",
        };

        string na = NameOf(a), nb = NameOf(b);
        if (string.IsNullOrEmpty(na) || string.IsNullOrEmpty(nb)) return false;
        return _tmpRegLayout.TryGetValue(na, out var ra)
               && _tmpRegLayout.TryGetValue(nb, out var rb)
               && ra == rb;
    }
    private void EmitFusedDivMod(Binary primary, Val quotDst, Val remDst)
    {
        var opType = DivModOpType(primary);     // unsigned, gated to 8- or 16-bit in DetectDivModFusions
        LoadIntoReg(primary.Src1, "R24", opType);
        LoadIntoReg(primary.Src2, "R18", opType);
        if (opType.SizeOf() == 2)
        {
            Emit("CALL", "__div16");             // R24:R25 = quotient, R26:R27 = remainder
            Emit("MOVW", "R20", "R26");          // stash remainder in R21:R20
            StoreRegInto("R24", quotDst, opType);
            Emit("MOVW", "R24", "R20");          // remainder -> R24:R25
            StoreRegInto("R24", remDst, opType);
        }
        else
        {
            Emit("CALL", "__div8");              // R24 = quotient, R25 = remainder
            Emit("MOV", "R19", "R25");           // stash remainder (R19 = divisor hi, dead at 8-bit)
            StoreRegInto("R24", quotDst, opType);
            Emit("MOV", "R24", "R19");           // remainder -> R24
            StoreRegInto("R24", remDst, opType);
        }
    }

    // Detects the byte-pack idiom -- result = (hi << 8) <op> lo, op in {Add, BitOr} -- in a
    // single basic block and records the fusion. The shift's destination must be a 16-bit
    // value used only by the combine; the other combine operand (lo) must be a byte (so its
    // value lands entirely in the low byte with no carry/overlap). Both operand orders of a
    // commutative combine are handled. Between the two ops nothing may rewrite hi or lo, the
    // shift's result must stay untouched, and no control flow may intervene.
    private void DetectBytePackFusions(Function func)
    {
        _bytePackFuse.Clear();
        _bytePackSkip.Clear();
        var body = func.Body;

        // tmp is safe to drop only if the combine is its sole reader.
        int UsesOf(Val v)
        {
            int c = 0;
            foreach (var ins in body)
                if (TouchesVal(ins, v, read: true)) c++;
            return c;
        }

        for (int i = 0; i < body.Count; i++)
        {
            if (body[i] is not Binary sh || sh.Op != IrBinOp.LShift) continue;
            if (sh.Src2 is not Constant { Value: 8 }) continue;
            if (GetValType(sh.Dst).SizeOf() != 2) continue;          // shift result is 16-bit
            Val tmp = sh.Dst;

            for (int j = i + 1; j < body.Count; j++)
            {
                var inst = body[j];

                if (inst is Binary cmb && cmb.Op is IrBinOp.Add or IrBinOp.BitOr
                    && GetValType(cmb.Dst).SizeOf() == 2)
                {
                    Val? lo = Equals(cmb.Src1, tmp) ? cmb.Src2
                            : Equals(cmb.Src2, tmp) ? cmb.Src1 : null;
                    if (lo != null && GetValType(lo).SizeOf() == 1 && UsesOf(tmp) == 1)
                    {
                        bool clean = true;
                        for (int k = i + 1; k < j && clean; k++)
                            if (TouchesVal(body[k], tmp, read: true)
                                || TouchesVal(body[k], sh.Src1, read: false)
                                || TouchesVal(body[k], lo, read: false))
                                clean = false;
                        if (clean)
                        {
                            _bytePackFuse[cmb] = (sh.Src1, lo);
                            _bytePackSkip.Add(sh);
                        }
                    }
                    break;   // tmp's combine resolved
                }

                if (!IsFusionTransparent(inst)
                    || TouchesVal(inst, tmp, read: true)
                    || TouchesVal(inst, sh.Src1, read: false))
                    break;
            }
        }
    }

    // Emits result = (hi << 8) | lo as a direct byte placement: low byte = lo, high byte =
    // the low byte of hi (matching a 16-bit shift-by-8). hi -> R25 first so loading lo into
    // R24 cannot clobber it (neither byte source is ever homed in the R24/R25 scratch pair).
    private void EmitBytePack(Binary combine, Val hi, Val lo)
    {
        LoadIntoReg(hi, "R25", DataType.UINT8);
        LoadIntoReg(lo, "R24", DataType.UINT8);
        StoreRegInto("R24", combine.Dst, GetValType(combine.Dst));
    }

    private void CompileBinary(Binary b)
    {
        if (_divModSkip.Contains(b)) return;                 // folded into its paired __div16
        if (_divModFuse.TryGetValue(b, out var pair))
        {
            EmitFusedDivMod(b, pair.Quot, pair.Rem);
            return;
        }
        if (_bytePackSkip.Contains(b)) return;               // dead `hi << 8`, folded into the pack
        if (_bytePackFuse.TryGetValue(b, out var bp))
        {
            EmitBytePack(b, bp.Hi, bp.Lo);
            return;
        }

        DataType type = GetValType(b.Dst);
        // Delegate float operations to soft-float routines.
        if (type == DataType.FLOAT
            || GetValType(b.Src1) == DataType.FLOAT
            || GetValType(b.Src2) == DataType.FLOAT)
        {
            CompileFloatBinary(b);
            return;
        }

        // `base + const` where base is a STATIC array's address folds at compile time:
        // the array lives at a fixed SRAM offset, so the sum is a link-time constant.
        // Slot field addressing (ArrayBase(slot) + fieldOffset) emits this on every
        // boxed-instance access; loading the folded address is 2 LDIs instead of
        // LDI/LDI + SUBI/SBCI.
        if (b.Op == IrBinOp.Add
            && b.Src1 is ArrayBase foldAb && b.Src2 is Constant foldC)
        {
            int abOff;
            bool known = _stackLayout.TryGetValue(foldAb.ArrayName, out abOff)
                      || _stackLayout.TryGetValue(foldAb.ArrayName + "__0", out abOff);
            if (known)
            {
                int addr = RamStart() + abOff + foldC.Value;
                Emit("LDI", "R24", $"lo8(0x{addr:X4})");
                Emit("LDI", "R25", $"hi8(0x{addr:X4})");
            }
            else
            {
                string lbl = AsmSymbol(foldAb.ArrayName);
                Emit("LDI", "R24", $"lo8({lbl}+{foldC.Value})");
                Emit("LDI", "R25", $"hi8({lbl}+{foldC.Value})");
            }
            StoreRegInto("R24", b.Dst, DataType.UINT16);
            return;
        }

        // Destination-targeted in-place fast path (8-bit reg-reg / immediate arithmetic):
        // compute the result directly in dst's home register, skipping the R24 stage and
        // the store-back (and the src1 load when dst == src1). Falls back to the staged
        // path below when AVR register classes or the operand shape don't permit it.
        if (TryCompileBinaryInPlace(b)) return;
        // For Div/Mod, shift and comparison ops the source may be wider than the
        // destination (e.g. uint16 >> 8 → uint8 must operate as 16-bit to read the
        // high byte; int32 < int32 → uint8 must compare all four bytes).
        var src1Type = GetValType(b.Src1);
        if (b.Op is IrBinOp.Equal or IrBinOp.NotEqual or IrBinOp.LessThan or IrBinOp.LessEqual
                 or IrBinOp.GreaterThan or IrBinOp.GreaterEqual)
            src1Type = CompareType(b.Src1, b.Src2);
        var opType = (b.Op is IrBinOp.Div or IrBinOp.FloorDiv or IrBinOp.Mod
                             or IrBinOp.RShift or IrBinOp.LShift or IrBinOp.BitAnd
                             or IrBinOp.BitOr or IrBinOp.BitXor
                             or IrBinOp.Equal or IrBinOp.NotEqual
                             or IrBinOp.LessThan or IrBinOp.LessEqual
                             or IrBinOp.GreaterThan or IrBinOp.GreaterEqual)
                     && src1Type.SizeOf() > type.SizeOf()
            ? src1Type
            : type;
        bool is16 = opType.SizeOf() == 2;
        bool is32 = opType.SizeOf() == 4;
        LoadIntoReg(b.Src1, "R24", opType);

        bool usedImm = false;
        if (b.Src2 is Constant c2)
        {
            int val = c2.Value;
            if (is32)
            {
                switch (b.Op)
                {
                    case IrBinOp.BitAnd:
                        Emit("ANDI", "R24", $"{val & 0xFF}");
                        Emit("ANDI", "R25", $"{(val >> 8) & 0xFF}");
                        Emit("ANDI", "R22", $"{(val >> 16) & 0xFF}");
                        Emit("ANDI", "R23", $"{(val >> 24) & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.BitOr:
                        Emit("ORI", "R24", $"{val & 0xFF}");
                        Emit("ORI", "R25", $"{(val >> 8) & 0xFF}");
                        Emit("ORI", "R22", $"{(val >> 16) & 0xFF}");
                        Emit("ORI", "R23", $"{(val >> 24) & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.RShift:
                    {
                        int byteShift = val / 8;
                        int bitShift  = val % 8;
                        bool s32 = IsSignedType(type);
                        // Sign-fill byte for the bytes vacated by a whole-byte shift (0xFF if the
                        // value is negative, else 0x00). Computed from the MSB R23 before the moves
                        // overwrite it; R26 is scratch in the constant-operand path. Without this a
                        // signed >> by 8..31 shifts in zeros (logical) instead of the sign.
                        if (s32 && byteShift >= 1) { Emit("CLR","R26"); Emit("SBRC","R23","7"); Emit("COM","R26"); }
                        if (byteShift >= 4)
                        {
                            if (s32) { Emit("MOV","R24","R26"); Emit("MOV","R25","R26"); Emit("MOV","R22","R26"); Emit("MOV","R23","R26"); }
                            else { Emit("CLR","R24"); Emit("CLR","R25"); Emit("CLR","R22"); Emit("CLR","R23"); }
                        }
                        else if (byteShift == 3) { Emit("MOV","R24","R23"); if (s32) { Emit("MOV","R25","R26"); Emit("MOV","R22","R26"); Emit("MOV","R23","R26"); } else { Emit("CLR","R25"); Emit("CLR","R22"); Emit("CLR","R23"); } }
                        else if (byteShift == 2) { Emit("MOV","R24","R22"); Emit("MOV","R25","R23"); if (s32) { Emit("MOV","R22","R26"); Emit("MOV","R23","R26"); } else { Emit("CLR","R22"); Emit("CLR","R23"); } }
                        else if (byteShift == 1) { Emit("MOV","R24","R25"); Emit("MOV","R25","R22"); Emit("MOV","R22","R23"); if (s32) Emit("MOV","R23","R26"); else Emit("CLR","R23"); }
                        for (int i = 0; i < bitShift; i++)
                        {
                            if (s32) Emit("ASR","R23"); else Emit("LSR","R23");
                            Emit("ROR","R22"); Emit("ROR","R25"); Emit("ROR","R24");
                        }
                        usedImm = true;
                        break;
                    }
                    case IrBinOp.LShift:
                    {
                        int byteShift = val / 8;
                        int bitShift  = val % 8;
                        if (byteShift >= 4) { Emit("CLR","R24"); Emit("CLR","R25"); Emit("CLR","R22"); Emit("CLR","R23"); }
                        else if (byteShift == 3) { Emit("MOV","R23","R24"); Emit("CLR","R24"); Emit("CLR","R25"); Emit("CLR","R22"); }
                        else if (byteShift == 2) { Emit("MOV","R23","R25"); Emit("MOV","R22","R24"); Emit("CLR","R24"); Emit("CLR","R25"); }
                        else if (byteShift == 1) { Emit("MOV","R23","R22"); Emit("MOV","R22","R25"); Emit("MOV","R25","R24"); Emit("CLR","R24"); }
                        for (int i = 0; i < bitShift; i++) { Emit("LSL","R24"); Emit("ROL","R25"); Emit("ROL","R22"); Emit("ROL","R23"); }
                        usedImm = true;
                        break;
                    }
                    case IrBinOp.Add:
                    {
                        int neg = -val;
                        Emit("SUBI", "R24", $"{(byte)(neg & 0xFF)}");
                        Emit("SBCI", "R25", $"{(byte)((neg >> 8) & 0xFF)}");
                        Emit("SBCI", "R22", $"{(byte)((neg >> 16) & 0xFF)}");
                        Emit("SBCI", "R23", $"{(byte)((neg >> 24) & 0xFF)}");
                        usedImm = true;
                        break;
                    }
                    case IrBinOp.Sub:
                        Emit("SUBI", "R24", $"{val & 0xFF}");
                        Emit("SBCI", "R25", $"{(val >> 8) & 0xFF}");
                        Emit("SBCI", "R22", $"{(val >> 16) & 0xFF}");
                        Emit("SBCI", "R23", $"{(val >> 24) & 0xFF}");
                        usedImm = true;
                        break;
                }
            }
            else if (!is16)
            {
                switch (b.Op)
                {
                    case IrBinOp.Add:
                        if (val == 1) Emit("INC", "R24");
                        else if (val == 255) Emit("DEC", "R24");
                        else Emit("SUBI", "R24", $"{(byte)(-val)}");
                        usedImm = true;
                        break;
                    case IrBinOp.Sub:
                        if (val == 1) Emit("DEC", "R24");
                        else if (val == 255) Emit("INC", "R24");
                        else Emit("SUBI", "R24", $"{val & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.BitAnd:
                        Emit("ANDI", "R24", $"{val & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.BitOr:
                        Emit("ORI", "R24", $"{val & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.LShift:
                        // A shift count >= 8 on an 8-bit value yields 0, not value & 7 of it.
                        if (val >= 8) Emit("CLR", "R24");
                        else for (int i = 0; i < val; i++) Emit("LSL", "R24");
                        usedImm = true;
                        break;
                    case IrBinOp.RShift:
                        if (IsSignedType(type))
                            // Signed >> saturates the sign bit; ASR 7 already fills all bits.
                            for (int i = 0; i < Math.Min(val, 7); i++) Emit("ASR", "R24");
                        else if (val >= 8) Emit("CLR", "R24");
                        else for (int i = 0; i < val; i++) Emit("LSR", "R24");
                        usedImm = true;
                        break;
                }
            }
            else
            {
                switch (b.Op)
                {
                    case IrBinOp.Add:
                        // ADIW R24, k is a 1-word, 2-cycle instruction for k in 1..63.
                        // SUBI+SBCI is 2 words / 4 cycles.  ADIW also handles k=0 (NOP-equivalent).
                        if (val >= 0 && val <= 63)
                            Emit("ADIW", "R24", $"{val}");
                        else if (val >= -63 && val < 0)
                            Emit("SBIW", "R24", $"{-val}");
                        else { int neg = -val; Emit("SUBI", "R24", $"{(byte)(neg & 0xFF)}"); Emit("SBCI", "R25", $"{(byte)((neg >> 8) & 0xFF)}"); }
                        usedImm = true;
                        break;
                    case IrBinOp.Sub:
                        if (val >= 0 && val <= 63)
                            Emit("SBIW", "R24", $"{val}");
                        else if (val >= -63 && val < 0)
                            Emit("ADIW", "R24", $"{-val}");
                        else { Emit("SUBI", "R24", $"{(byte)(val & 0xFF)}"); Emit("SBCI", "R25", $"{(byte)((val >> 8) & 0xFF)}"); }
                        usedImm = true;
                        break;
                    case IrBinOp.RShift:
                    {
                        int byteShift = val / 8;
                        int bitShift  = val % 8;
                        bool s16 = IsSignedType(opType);
                        if (byteShift >= 2)
                        {
                            // Shift >= 16: result is all sign bits. SBC R24,R24 leaves 0xFF/0x00
                            // from carry; both bytes must take it (a signed -1 is 0xFFFF, not 0x00FF).
                            if (s16) { Emit("MOV","R24","R25"); Emit("LSL","R24"); Emit("SBC","R24","R24"); Emit("MOV","R25","R24"); }
                            else { Emit("CLR","R24"); Emit("CLR","R25"); }
                        }
                        else if (byteShift == 1)
                        {
                            Emit("MOV","R24","R25");          // low byte := old high byte
                            // Vacated high byte must be the sign extension (0xFF if negative),
                            // not zero — otherwise a signed >> by 8..15 shifts in zeros (logical).
                            if (s16) { Emit("CLR","R25"); Emit("SBRC","R24","7"); Emit("COM","R25"); }
                            else Emit("CLR","R25");
                        }
                        for (int i = 0; i < bitShift; i++)
                        {
                            if (s16) Emit("ASR","R25"); else Emit("LSR","R25");
                            Emit("ROR","R24");
                        }
                        usedImm = true;
                        break;
                    }
                    case IrBinOp.LShift:
                    {
                        int byteShift = val / 8;
                        int bitShift  = val % 8;
                        if (byteShift >= 2) { Emit("CLR","R24"); Emit("CLR","R25"); }
                        else if (byteShift == 1) { Emit("MOV","R25","R24"); Emit("CLR","R24"); }
                        for (int i = 0; i < bitShift; i++) { Emit("LSL","R24"); Emit("ROL","R25"); }
                        usedImm = true;
                        break;
                    }
                }
            }
        }

        // Second operand. When it already lives in a home register of the matching
        // width, use that register pair directly as the ALU operand instead of staging
        // it through R18 — this drops one MOV per reg-reg arithmetic op (the codegen's
        // "stage-through-R18" pattern is otherwise pure overhead for register-resident
        // operands). Only for non-widening reg-reg ops; variable shifts clobber R18 and
        // 32-bit values have no register homes, so both keep staging.
        string s2lo = "R18", s2hi = "R19";
        if (!usedImm)
        {
            bool coalesceable = !is32
                && b.Op is IrBinOp.Add or IrBinOp.Sub or IrBinOp.BitAnd
                        or IrBinOp.BitOr or IrBinOp.BitXor
                && GetValType(b.Src2).SizeOf() == opType.SizeOf();
            string? home = coalesceable ? OperandHomeReg(b.Src2) : null;
            if (home != null) { s2lo = home; s2hi = GetHighReg(home); }
            else LoadIntoReg(b.Src2, "R18", opType);
        }

        switch (b.Op)
        {
            case IrBinOp.Add:
                if (!usedImm)
                {
                    Emit("ADD", "R24", s2lo);
                    if (is16 || is32) Emit("ADC", "R25", s2hi);
                    if (is32) { Emit("ADC", "R22", "R20"); Emit("ADC", "R23", "R21"); }
                }

                break;
            case IrBinOp.Sub:
                if (!usedImm)
                {
                    Emit("SUB", "R24", s2lo);
                    if (is16 || is32) Emit("SBC", "R25", s2hi);
                    if (is32) { Emit("SBC", "R22", "R20"); Emit("SBC", "R23", "R21"); }
                }

                break;
            case IrBinOp.BitAnd:
                if (!usedImm)
                {
                    Emit("AND", "R24", s2lo);
                    if (is16 || is32) Emit("AND", "R25", s2hi);
                    if (is32) { Emit("AND", "R22", "R20"); Emit("AND", "R23", "R21"); }
                }

                break;
            case IrBinOp.BitOr:
                if (!usedImm)
                {
                    Emit("OR", "R24", s2lo);
                    if (is16 || is32) Emit("OR", "R25", s2hi);
                    if (is32) { Emit("OR", "R22", "R20"); Emit("OR", "R23", "R21"); }
                }

                break;
            case IrBinOp.BitXor:
                Emit("EOR", "R24", s2lo);
                if (is16 || is32) Emit("EOR", "R25", s2hi);
                if (is32) { Emit("EOR", "R22", "R20"); Emit("EOR", "R23", "R21"); }
                break;
            case IrBinOp.LShift:
                if (!usedImm)
                {
                    var ls = MakeLabel("L_SHIFT_START");
                    var ld = MakeLabel("L_SHIFT_DONE");
                    EmitLabel(ls);
                    Emit("TST", "R18");
                    EmitBranch("BREQ", ld);
                    Emit("LSL", "R24");
                    if (is16 || is32) Emit("ROL", "R25");
                    if (is32) { Emit("ROL", "R22"); Emit("ROL", "R23"); }
                    Emit("DEC", "R18");
                    Emit("RJMP", ls);
                    EmitLabel(ld);
                }

                break;
            case IrBinOp.RShift:
                if (!usedImm)
                {
                    var rs = MakeLabel("L_SHIFT_START");
                    var rd = MakeLabel("L_SHIFT_DONE");
                    EmitLabel(rs);
                    Emit("TST", "R18");
                    EmitBranch("BREQ", rd);
                    if (is32)
                    {
                        if (IsSignedType(type)) Emit("ASR", "R23"); else Emit("LSR", "R23");
                        Emit("ROR", "R22");
                        Emit("ROR", "R25");
                        Emit("ROR", "R24");
                    }
                    else if (is16)
                    {
                        if (IsSignedType(type)) Emit("ASR", "R25"); else Emit("LSR", "R25");
                        Emit("ROR", "R24");
                    }
                    else
                    {
                        if (IsSignedType(type)) Emit("ASR", "R24"); else Emit("LSR", "R24");
                    }

                    Emit("DEC", "R18");
                    Emit("RJMP", rs);
                    EmitLabel(rd);
                }

                break;
            case IrBinOp.Mul:
                if (is32)
                {
                    // 32-bit product (low 32 bits) via the runtime routine; the inline 8-bit
                    // fallthrough below would otherwise multiply only the low bytes.
                    Emit("CALL", "__mul32");
                }
                else if (is16)
                {
                    // 16x16 -> 16-bit product (low 16 bits only).
                    // a = R25:R24 (hi:lo), b = R19:R18 (hi:lo).
                    if (IsSignedType(type))
                    {
                        // Signed path: MULSU requires both operands in R16-R23.
                        // R24/R25 are outside that range, so copy them to R22/R23.
                        // R22 = a_hi (copy of R25), R23 = a_lo (copy of R24).
                        Emit("MUL",   "R24", "R18");  // unsigned lo×lo -> R1:R0
                        Emit("MOV",   "R20", "R0");   // result_lo
                        Emit("MOV",   "R21", "R1");   // partial_hi
                        Emit("MOV",   "R22", "R25");  // a_hi -> R22 (within R16-R23)
                        Emit("MULSU", "R22", "R18");  // signed(a_hi) × unsigned(b_lo) -> R1:R0
                        Emit("ADD",   "R21", "R0");   // partial_hi += R0
                        Emit("MOV",   "R23", "R24");  // a_lo -> R23 (within R16-R23)
                        Emit("MULSU", "R19", "R23");  // signed(b_hi) × unsigned(a_lo) -> R1:R0
                        Emit("ADD",   "R21", "R0");   // partial_hi += R0
                        Emit("MOV",   "R24", "R20");
                        Emit("MOV",   "R25", "R21");
                    }
                    else
                    {
                        // Unsigned path: all MUL (unsigned × unsigned).
                        Emit("MUL", "R24", "R18");  // a_lo * b_lo -> R1:R0
                        Emit("MOV", "R20", "R0");   // result_lo
                        Emit("MOV", "R21", "R1");   // result_hi (partial)
                        Emit("MUL", "R24", "R19");  // a_lo * b_hi -> R1:R0
                        Emit("ADD", "R21", "R0");   // result_hi += low(a_lo*b_hi)
                        Emit("MUL", "R25", "R18");  // a_hi * b_lo -> R1:R0
                        Emit("ADD", "R21", "R0");   // result_hi += low(a_hi*b_lo)
                        Emit("MOV", "R24", "R20");
                        Emit("MOV", "R25", "R21");
                    }
                }
                else
                {
                    Emit("MUL", "R24", "R18");
                    Emit("MOV", "R24", "R0");
                }
                Emit("CLR", "R1");
                break;
            case IrBinOp.Div:
            case IrBinOp.FloorDiv:
                EmitDivModCall(DivModRoutine(false, is32, is16, IsSignedComparison(b.Src1, b.Src2)), is32);
                break;
            case IrBinOp.Mod:
                EmitDivModCall(DivModRoutine(true, is32, is16, IsSignedComparison(b.Src1, b.Src2)), is32);
                break;
            case IrBinOp.Equal:
            {
                if (!usedImm)
                {
                    EmitCompareOperands(is16, is32);
                }

                var sk = MakeLabel("L_SKIP");
                Emit("LDI", "R24", "1");
                EmitBranch("BREQ", sk);
                Emit("LDI", "R24", "0");
                EmitLabel(sk);
                EmitBoolWiden(type);
                break;
            }
            case IrBinOp.NotEqual:
            {
                if (!usedImm)
                {
                    EmitCompareOperands(is16, is32);
                }

                var sk = MakeLabel("L_SKIP");
                Emit("LDI", "R24", "1");
                EmitBranch("BRNE", sk);
                Emit("LDI", "R24", "0");
                EmitLabel(sk);
                EmitBoolWiden(type);
                break;
            }
            case IrBinOp.LessThan:
            {
                if (!usedImm)
                {
                    EmitCompareOperands(is16, is32);
                }

                var sk = MakeLabel("L_SKIP");
                Emit("LDI", "R24", "1");
                EmitBranch(IsSignedComparison(b.Src1, b.Src2) ? "BRLT" : "BRLO", sk);
                Emit("LDI", "R24", "0");
                EmitLabel(sk);
                EmitBoolWiden(type);
                break;
            }
            case IrBinOp.GreaterEqual:
            {
                if (!usedImm)
                {
                    EmitCompareOperands(is16, is32);
                }

                var sk = MakeLabel("L_SKIP");
                Emit("LDI", "R24", "1");
                EmitBranch(IsSignedComparison(b.Src1, b.Src2) ? "BRGE" : "BRSH", sk);
                Emit("LDI", "R24", "0");
                EmitLabel(sk);
                EmitBoolWiden(type);
                break;
            }
            case IrBinOp.GreaterThan:
            {
                if (!usedImm)
                {
                    EmitCompareOperands(is16, is32);
                }

                var lt = MakeLabel("L_TRUE");
                var ld2 = MakeLabel("L_DONE");
                EmitBranch("BREQ", ld2);
                EmitBranch(IsSignedComparison(b.Src1, b.Src2) ? "BRGE" : "BRSH", lt);
                EmitLabel(ld2);
                Emit("LDI", "R24", "0");
                var lf = MakeLabel("L_FINAL");
                Emit("RJMP", lf);
                EmitLabel(lt);
                Emit("LDI", "R24", "1");
                EmitLabel(lf);
                EmitBoolWiden(type);
                break;
            }
            case IrBinOp.LessEqual:
            {
                if (!usedImm)
                {
                    EmitCompareOperands(is16, is32);
                }

                var lt = MakeLabel("L_TRUE");
                EmitBranch(IsSignedComparison(b.Src1, b.Src2) ? "BRLT" : "BRLO", lt);
                EmitBranch("BREQ", lt);
                Emit("LDI", "R24", "0");
                var lf = MakeLabel("L_FINAL");
                Emit("RJMP", lf);
                EmitLabel(lt);
                Emit("LDI", "R24", "1");
                EmitLabel(lf);
                EmitBoolWiden(type);
                break;
            }
        }

        StoreRegInto("R24", b.Dst, type);
    }

    private void CompileBitSet(BitSet bs)
    {
        if (bs.Target is MemoryAddress { Address: >= 0x20 and <= 0x3F } mem)
        {
            Emit("SBI", $"0x{mem.Address - 0x20:X2}", $"{bs.Bit}");
            return;
        }

        LoadIntoReg(bs.Target, "R24");
        Emit("ORI", "R24", $"{1 << bs.Bit}");
        StoreRegInto("R24", bs.Target);
    }

    private void CompileBitClear(BitClear bc)
    {
        if (bc.Target is MemoryAddress { Address: >= 0x20 and <= 0x3F } mem)
        {
            Emit("CBI", $"0x{mem.Address - 0x20:X2}", $"{bc.Bit}");
            return;
        }

        LoadIntoReg(bc.Target, "R24");
        Emit("ANDI", "R24", $"{(byte)~(1 << bc.Bit)}");
        StoreRegInto("R24", bc.Target);
    }

    private void CompileBitCheck(BitCheck bck)
    {
        if (bck.Source is MemoryAddress { Address: >= 0x20 and <= 0x3F } mem)
        {
            var lF = MakeLabel("L_BIT_FALSE");
            var lD = MakeLabel("L_BIT_DONE");
            Emit("SBIS", $"0x{mem.Address - 0x20:X2}", $"{bck.Bit}");
            Emit("RJMP", lF);
            Emit("LDI", "R24", "1");
            Emit("RJMP", lD);
            EmitLabel(lF);
            Emit("LDI", "R24", "0");
            EmitLabel(lD);
            StoreRegInto("R24", bck.Dst);
            return;
        }

        LoadIntoReg(bck.Source, "R24");
        Emit("ANDI", "R24", $"{1 << bck.Bit}");
        var sk = MakeLabel("L_SKIP");
        Emit("LDI", "R18", "1");
        EmitBranch("BRNE", sk);
        Emit("LDI", "R18", "0");
        EmitLabel(sk);
        StoreRegInto("R18", bck.Dst);
    }

    private void CompileBitWrite(BitWrite bw)
    {
        if (bw.Target is MemoryAddress { Address: >= 0x20 and <= 0x3F } mem)
        {
            if (bw.Src is Constant c)
            {
                if (c.Value != 0)
                    Emit("SBI", $"0x{mem.Address - 0x20:X2}", $"{bw.Bit}");
                else
                    Emit("CBI", $"0x{mem.Address - 0x20:X2}", $"{bw.Bit}");
                return;
            }
            LoadIntoReg(bw.Src, "R24");
            var sk = MakeLabel("L_BIT_WRITE_SKIP");
            var dn = MakeLabel("L_BIT_WRITE_DONE");
            Emit("TST", "R24");
            EmitBranch("BREQ", sk);
            Emit("SBI", $"0x{mem.Address - 0x20:X2}", $"{bw.Bit}");
            Emit("RJMP", dn);
            EmitLabel(sk);
            Emit("CBI", $"0x{mem.Address - 0x20:X2}", $"{bw.Bit}");
            EmitLabel(dn);
            return;
        }

        if (bw.Src is Constant cv)
        {
            LoadIntoReg(bw.Target, "R18");
            if (cv.Value != 0)
                Emit("ORI", "R18", $"{1 << bw.Bit}");
            else
                Emit("ANDI", "R18", $"{(byte)~(1 << bw.Bit)}");
            StoreRegInto("R18", bw.Target);
            return;
        }

        LoadIntoReg(bw.Src, "R24");
        LoadIntoReg(bw.Target, "R18");
        var sk2 = MakeLabel("L_BIT_WRITE_SKIP");
        var dn2 = MakeLabel("L_BIT_WRITE_DONE");
        Emit("TST", "R24");
        EmitBranch("BREQ", sk2);
        Emit("ORI", "R18", $"{1 << bw.Bit}");
        Emit("RJMP", dn2);
        EmitLabel(sk2);
        Emit("ANDI", "R18", $"{(byte)~(1 << bw.Bit)}");
        EmitLabel(dn2);
        StoreRegInto("R18", bw.Target);
    }

    private void CompileJumpIfBitSet(JumpIfBitSet jbs)
    {
        if (jbs.Source is MemoryAddress { Address: >= 0x20 and <= 0x3F } mem)
        {
            Emit("SBIC", $"0x{mem.Address - 0x20:X2}", $"{jbs.Bit}");
            Emit("RJMP", jbs.Target);
            return;
        }

        LoadIntoReg(jbs.Source, "R24");
        Emit("ANDI", "R24", $"{1 << jbs.Bit}");
        EmitBranch("BRNE", jbs.Target);
    }

    private void CompileJumpIfBitClear(JumpIfBitClear jbc)
    {
        if (jbc.Source is MemoryAddress { Address: >= 0x20 and <= 0x3F } mem)
        {
            Emit("SBIS", $"0x{mem.Address - 0x20:X2}", $"{jbc.Bit}");
            Emit("RJMP", jbc.Target);
            return;
        }

        LoadIntoReg(jbc.Source, "R24");
        Emit("ANDI", "R24", $"{1 << jbc.Bit}");
        EmitBranch("BREQ", jbc.Target);
    }

    private void CompileAugAssign(AugAssign aa)
    {
        var type = GetValType(aa.Target);
        var is16 = type.SizeOf() == 2;
        var is32 = type.SizeOf() == 4;

        // The in-place fast paths below are 8/16-bit only: every immediate and
        // register variant touches at most R24:R25, so a 4-byte target had its two
        // high bytes silently dropped (`value -= 100000` on a uint32 emitted a lone
        // SUBI of the low byte). Route 32-bit (and float, same size) through the
        // general Binary lowering, which handles the full width.
        if (is32)
        {
            CompileBinary(new Binary(aa.Op, aa.Target, aa.Operand, aa.Target));
            return;
        }

        LoadIntoReg(aa.Target, "R24", type);

        var usedImm = false;
        if (aa.Operand is Constant c)
        {
            var val = c.Value;
            if (!is16)
            {
                switch (aa.Op)
                {
                    case IrBinOp.Add:
                        if (val == 1) Emit("INC", "R24");
                        else if (val == 255) Emit("DEC", "R24");
                        else Emit("SUBI", "R24", $"{(byte)(-val)}");
                        usedImm = true;
                        break;
                    case IrBinOp.Sub:
                        if (val == 1) Emit("DEC", "R24");
                        else if (val == 255) Emit("INC", "R24");
                        else Emit("SUBI", "R24", $"{val & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.BitAnd:
                        Emit("ANDI", "R24", $"{val & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.BitOr:
                        Emit("ORI", "R24", $"{val & 0xFF}");
                        usedImm = true;
                        break;
                    case IrBinOp.BitXor:
                        Emit("LDI", "R18", $"{val & 0xFF}");
                        Emit("EOR", "R24", "R18");
                        usedImm = true;
                        break;
                    case IrBinOp.LShift:
                        // A shift count >= 8 on an 8-bit value yields 0, not value & 7 of it.
                        if (val >= 8) Emit("CLR", "R24");
                        else for (int i = 0; i < val; i++) Emit("LSL", "R24");
                        usedImm = true;
                        break;
                    case IrBinOp.RShift:
                        if (IsSignedType(type))
                            // Signed >> saturates the sign bit; ASR 7 already fills all bits.
                            for (int i = 0; i < Math.Min(val, 7); i++) Emit("ASR", "R24");
                        else if (val >= 8) Emit("CLR", "R24");
                        else for (int i = 0; i < val; i++) Emit("LSR", "R24");
                        usedImm = true;
                        break;
                    case IrBinOp.Mul:
                    case IrBinOp.Div:
                    case IrBinOp.FloorDiv:
                    case IrBinOp.Mod:
                    case IrBinOp.Equal:
                    case IrBinOp.NotEqual:
                    case IrBinOp.LessThan:
                    case IrBinOp.LessEqual:
                    case IrBinOp.GreaterThan:
                    case IrBinOp.GreaterEqual:
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
            else
            {
                switch (aa.Op)
                {
                    case IrBinOp.Add:
                        if (val >= 0 && val <= 63)
                            Emit("ADIW", "R24", $"{val}");
                        else if (val >= -63 && val < 0)
                            Emit("SBIW", "R24", $"{-val}");
                        else { var neg = -val; Emit("SUBI", "R24", $"{(byte)(neg & 0xFF)}"); Emit("SBCI", "R25", $"{(byte)((neg >> 8) & 0xFF)}"); }
                        usedImm = true;
                        break;
                    case IrBinOp.Sub:
                        if (val >= 0 && val <= 63)
                            Emit("SBIW", "R24", $"{val}");
                        else if (val >= -63 && val < 0)
                            Emit("ADIW", "R24", $"{-val}");
                        else { Emit("SUBI", "R24", $"{(byte)(val & 0xFF)}"); Emit("SBCI", "R25", $"{(byte)((val >> 8) & 0xFF)}"); }
                        usedImm = true;
                        break;
                    default:
                        Emit("LDI", "R18", $"{val & 0xFF}");
                        Emit("LDI", "R19", $"{(val >> 8) & 0xFF}");
                        break;
                }
            }
        }

        if (!usedImm) LoadIntoReg(aa.Operand, "R18", type);

        if (!usedImm)
        {
            switch (aa.Op)
            {
                case IrBinOp.Add:
                    Emit("ADD", "R24", "R18");
                    if (is16)
                        Emit("ADC", "R25", "R19");
                    break;
                case IrBinOp.Sub:
                    Emit("SUB", "R24", "R18");
                    if (is16) Emit("SBC", "R25", "R19");
                    break;
                case IrBinOp.BitAnd:
                    Emit("AND", "R24", "R18");
                    if (is16) Emit("AND", "R25", "R19");
                    break;
                case IrBinOp.BitOr:
                    Emit("OR", "R24", "R18");
                    if (is16) Emit("OR", "R25", "R19");
                    break;
                case IrBinOp.BitXor:
                    Emit("EOR", "R24", "R18");
                    if (is16) Emit("EOR", "R25", "R19");
                    break;
                case IrBinOp.LShift:
                {
                    var ls = MakeLabel("L_AUG_LSHIFT");
                    var ld = MakeLabel("L_AUG_LSHIFT_DONE");
                    EmitLabel(ls);
                    Emit("TST", "R18");
                    EmitBranch("BREQ", ld);
                    Emit("LSL", "R24");
                    if (is16) Emit("ROL", "R25");
                    Emit("DEC", "R18");
                    Emit("RJMP", ls);
                    EmitLabel(ld);
                    break;
                }
                case IrBinOp.RShift:
                {
                    var rs = MakeLabel("L_AUG_RSHIFT");
                    var rd = MakeLabel("L_AUG_RSHIFT_DONE");
                    EmitLabel(rs);
                    Emit("TST", "R18");
                    EmitBranch("BREQ", rd);
                    if (is16)
                    {
                        if (IsSignedType(type)) Emit("ASR", "R25"); else Emit("LSR", "R25");
                        Emit("ROR", "R24");
                    }
                    else
                    {
                        if (IsSignedType(type)) Emit("ASR", "R24"); else Emit("LSR", "R24");
                    }

                    Emit("DEC", "R18");
                    Emit("RJMP", rs);
                    EmitLabel(rd);
                    break;
                }
                case IrBinOp.Mul:
                    if (is32)
                    {
                        Emit("CALL", "__mul32");
                    }
                    else if (is16)
                    {
                        // a = R25:R24 (hi:lo), b = R19:R18 (hi:lo).
                        if (IsSignedType(type))
                        {
                            // Signed: MULSU requires operands in R16-R23.
                            // Copy a_hi/a_lo into R22/R23 (within range).
                            Emit("MUL",   "R24", "R18");  // unsigned lo×lo -> R1:R0
                            Emit("MOV",   "R20", "R0");
                            Emit("MOV",   "R21", "R1");
                            Emit("MOV",   "R22", "R25");  // a_hi -> R22
                            Emit("MULSU", "R22", "R18");  // signed(a_hi) × unsigned(b_lo)
                            Emit("ADD",   "R21", "R0");
                            Emit("MOV",   "R23", "R24");  // a_lo -> R23
                            Emit("MULSU", "R19", "R23");  // signed(b_hi) × unsigned(a_lo)
                            Emit("ADD",   "R21", "R0");
                            Emit("MOV",   "R24", "R20");
                            Emit("MOV",   "R25", "R21");
                        }
                        else
                        {
                            Emit("MUL", "R24", "R18");
                            Emit("MOV", "R20", "R0");
                            Emit("MOV", "R21", "R1");
                            Emit("MUL", "R24", "R19");
                            Emit("ADD", "R21", "R0");
                            Emit("MUL", "R25", "R18");
                            Emit("ADD", "R21", "R0");
                            Emit("MOV", "R24", "R20");
                            Emit("MOV", "R25", "R21");
                        }
                    }
                    else
                    {
                        Emit("MUL", "R24", "R18");
                        Emit("MOV", "R24", "R0");
                    }
                    Emit("CLR", "R1");
                    break;
                case IrBinOp.Div:
                case IrBinOp.FloorDiv:
                    EmitDivModCall(DivModRoutine(false, is32, is16, IsSignedComparison(aa.Target, aa.Operand)), is32);
                    break;
                case IrBinOp.Mod:
                    EmitDivModCall(DivModRoutine(true, is32, is16, IsSignedComparison(aa.Target, aa.Operand)), is32);
                    break;
                case IrBinOp.Equal:
                case IrBinOp.NotEqual:
                case IrBinOp.LessThan:
                case IrBinOp.LessEqual:
                case IrBinOp.GreaterThan:
                case IrBinOp.GreaterEqual:
                default: throw new Exception($"AugAssign op {aa.Op} not implemented in AVR backend");
            }
        }

        StoreRegInto("R24", aa.Target, type);
    }


    /// <summary>
    /// True when the byte offset of the last element does not fit in eight bits, so the index
    /// has to be carried as a register pair. Below that an 8-bit index reaches every element
    /// and the carry into Z's high byte is the only widening needed, which is the cheap path
    /// every small array keeps.
    /// </summary>
    private static bool NeedsWideIndex(int count, int elemSize) => count * elemSize > 256;

    private void CompileArrayLoad(ArrayLoad al)
    {
        var elemSize = al.ElemType.SizeOf();
        var regs = ElementByteRegs(al.ElemType);
        if (!_stackLayout.TryGetValue(al.ArrayName, out int baseOffset))
        {
            EmitComment("ArrayLoad: array not in stack_layout -- skip");
            return;
        }

        if (al.Index is Constant c)
        {
            var offset = baseOffset + c.Value * elemSize;
            // LDD displacement is 6-bit (max 63): the element's last byte must also fit.
            if (offset + elemSize - 1 < 64)
            {
                for (int k = 0; k < elemSize; k++) EmitSlotLoad(regs[k], offset + k);
            }
            else
            {
                for (int k = 0; k < elemSize; k++)
                    Emit("LDS", regs[k], $"0x{RamStart() + offset + k:X4}");
            }
        }
        else
        {
            EmitComment("ArrayLoad variable index via Z");
            EmitElementAddressIntoZ(al.Index, al.Count, elemSize, RamStart() + baseOffset);
            Emit("LD", regs[0], "Z");
            for (int k = 1; k < elemSize; k++) Emit("LDD", regs[k], $"Z+{k}");
        }

        StoreElementFromRegs(al.Dst, al.ElemType);
    }

    /// <summary>
    /// The registers that carry an array element's bytes, in memory order. An integer uses the
    /// uint32 layout LoadIntoReg/StoreRegInto speak (R24=b0, R25=b1, R22=b2, R23=b3); a float the
    /// layout LoadFloatIntoRegs/StoreFloatFromRegs speak (R22=b0 .. R25=b3). The load and the
    /// store moved only a uint16's two bytes, so an int32, uint32 or float element kept its low
    /// byte (or two) and read the rest from whatever the registers last held, and a run-time
    /// index was not scaled past x2: element k of an int32 array was read at byte k.
    /// </summary>
    private static string[] ElementByteRegs(DataType elemType) => elemType.SizeOf() switch
    {
        1 => ["R24"],
        2 => ["R24", "R25"],
        _ when elemType == DataType.FLOAT => ["R22", "R23", "R24", "R25"],
        _ => ["R24", "R25", "R22", "R23"],
    };

    private void LoadElementIntoRegs(Val src, DataType elemType)
    {
        if (elemType == DataType.FLOAT) LoadFloatIntoRegs(src);
        else LoadIntoReg(src, "R24", elemType);
    }

    private void StoreElementFromRegs(Val dst, DataType elemType)
    {
        if (elemType == DataType.FLOAT) StoreFloatFromRegs(dst);
        else StoreRegInto("R24", dst, elemType);
    }

    /// <summary>
    /// Z = <paramref name="absBase"/> + index * elemSize. Clobbers R24 (and R25 when the index is
    /// carried as a pair) and nothing else, so an element value held in R18-R23 survives it.
    /// </summary>
    private void EmitElementAddressIntoZ(Val index, int count, int elemSize, int absBase)
    {
        if (NeedsWideIndex(count, elemSize))
        {
            // The byte offset does not fit in eight bits, so the index has to be carried as a
            // PAIR. Loading it as one byte and adding the carry against R1 (which is zero)
            // discarded the high half: every element past the first 256 bytes aliased back
            // into them, silently. A uint16 array wrapped at index 128, because the doubling
            // overflowed too.
            LoadIntoReg(index, "R24", DataType.UINT16);
            for (int s = elemSize; s > 1; s >>= 1) { Emit("LSL", "R24"); Emit("ROL", "R25"); }
            Emit("LDI", "R30", $"low({absBase})");
            Emit("LDI", "R31", $"high({absBase})");
            Emit("ADD", "R30", "R24");
            Emit("ADC", "R31", "R25");
        }
        else
        {
            LoadIntoReg(index, "R24");
            for (int s = elemSize; s > 1; s >>= 1) Emit("LSL", "R24");
            Emit("LDI", "R30", $"low({absBase})");
            Emit("LDI", "R31", $"high({absBase})");
            Emit("ADD", "R30", "R24"); // Add offset to Z low byte (Generates carry if overflow)
            Emit("ADC", "R31", "R1");  // R1 == 0; avoids clobbering an R16 the allocator may hold
        }
    }

    // --- Constant fill runs -------------------------------------------------
    //
    // `self.buffer = bytearray(513)` lowers to 513 ArrayStore of the same constant
    // into consecutive indices of the same array, and each one costs a whole
    // instruction: 2 bytes inside the STD Y+q window, 4 bytes (STS) past it. On the
    // ssd1306 simpletest that single Python line was 1972 of the 4188 bytes of the
    // image. A counted loop writes the same bytes in 12 to 16.
    //
    // The run is only replaced when the loop is STRICTLY SMALLER than the unrolled
    // form it stands in for, measured with the same rule the emitter below uses, so
    // a short fill (the two byte `self.temp = bytearray(2)`) keeps its two stores and
    // no program can grow.

    /// Length of the constant fill run that starts at body index `start`, or 0.
    /// A run is a maximal sequence of ArrayStore into the SAME array, with the same
    /// element type, the same constant value, and consecutive constant indices.
    private static int FillRunLength(List<Instruction> body, int start, int limit)
    {
        if (body[start] is not ArrayStore { Index: Constant i0, Src: Constant v0 } first) return 0;
        int n = 1;
        int idx = i0.Value;
        for (int k = start + 1; k < limit; k++)
        {
            if (body[k] is not ArrayStore { Index: Constant ik, Src: Constant vk } a) break;
            if (a.ArrayName != first.ArrayName || a.ElemType != first.ElemType) break;
            if (vk.Value != v0.Value || ik.Value != idx + 1) break;
            idx = ik.Value;
            n++;
        }
        return n;
    }

    /// Bytes the unrolled form of a fill run costs, by the same rule CompileArrayStore
    /// uses: STD Y+q while the slot is inside the 6-bit displacement window, STS after.
    private int UnrolledFillBytes(int baseOffset, int firstIndex, int count, int elemSize)
    {
        int bytes = 0;
        for (int k = 0; k < count; k++)
        {
            int off = baseOffset + (firstIndex + k) * elemSize;
            bytes += off <= 63 ? 2 : 4;
            if (elemSize == 2) bytes += (off + 1) <= 63 ? 2 : 4;
        }
        return bytes;
    }

    /// Bytes the loop form costs. Kept next to the emitter so the two cannot drift.
    private static int LoopFillBytes(int count, int value, int elemSize)
    {
        int bytes = 4;                       // LDI Z low, LDI Z high
        if (value != 0) bytes += 2;          // LDI R24, value   (R1 is the zero register)
        if (elemSize == 2 && value != 0) bytes += 2;
        bytes += count <= 256 ? 2 : 4;       // counter: LDI R18 / LDI R26 + LDI R27
        bytes += 2 * elemSize;               // ST Z+ per element byte
        bytes += count <= 256 ? 4 : 4;       // DEC + BRNE, or SBIW + BRNE
        return bytes;
    }

    /// Emit the counted loop that fills `count` elements of `arrayName` starting at
    /// `firstIndex` with `value`. Scratch only: Z (R30/R31), R24 and R18 or X, all of
    /// which CompileArrayStore already treats as scratch (register homes are R2-R15).
    private void EmitConstantFill(string arrayName, int baseOffset, int firstIndex,
                                  int count, int value, DataType elemType)
    {
        int elemSize = elemType.SizeOf();
        int addr = RamStart() + baseOffset + firstIndex * elemSize;
        EmitComment($"fill {arrayName}[{firstIndex}..{firstIndex + count - 1}] = {value}");
        Emit("LDI", "R30", $"low({addr})");
        Emit("LDI", "R31", $"high({addr})");
        string valReg = "R1";                                  // the zero register
        if (value != 0) { Emit("LDI", "R24", $"{value & 0xFF}"); valReg = "R24"; }
        string hiReg = "R1";
        if (elemSize == 2 && value != 0)
        {
            Emit("LDI", "R25", $"{(value >> 8) & 0xFF}");
            hiReg = "R25";
        }
        var loop = MakeLabel("L_FILL");
        if (count <= 256)
        {
            // 256 iterations come out of LDI 0: DEC wraps 0 -> 255 and the loop runs 256 times.
            Emit("LDI", "R18", $"{count & 0xFF}");
            EmitLabel(loop);
            Emit("ST", "Z+", valReg);
            if (elemSize == 2) Emit("ST", "Z+", hiReg);
            Emit("DEC", "R18");
            Emit("BRNE", loop);
        }
        else
        {
            Emit("LDI", "R26", $"low({count})");
            Emit("LDI", "R27", $"high({count})");
            EmitLabel(loop);
            Emit("ST", "Z+", valReg);
            if (elemSize == 2) Emit("ST", "Z+", hiReg);
            Emit("SBIW", "R26", "1");
            Emit("BRNE", loop);
        }
    }

    /// Replaces the fill run starting at `start` when the loop is smaller, and returns
    /// how many body instructions it consumed (0 when the run is left unrolled).
    private int TryCompileFillRun(List<Instruction> body, int start, int limit)
    {
        int n = FillRunLength(body, start, limit);
        if (n < 2) return 0;
        var first = (ArrayStore)body[start];
        if (!_stackLayout.TryGetValue(first.ArrayName, out int baseOffset)) return 0;
        int elemSize = first.ElemType.SizeOf();
        if (elemSize is not (1 or 2)) return 0;
        int firstIndex = ((Constant)first.Index).Value;
        int value = ((Constant)first.Src).Value;
        if (UnrolledFillBytes(baseOffset, firstIndex, n, elemSize)
            <= LoopFillBytes(n, value, elemSize)) return 0;
        EmitConstantFill(first.ArrayName, baseOffset, firstIndex, n, value, first.ElemType);
        return n;
    }

    private void CompileArrayStore(ArrayStore ast)
    {
        var elemSize = ast.ElemType.SizeOf();
        var regs = ElementByteRegs(ast.ElemType);
        if (!_stackLayout.TryGetValue(ast.ArrayName, out int baseOffset))
        {
            EmitComment("ArrayStore: array not in stack_layout -- skip");
            return;
        }

        LoadElementIntoRegs(ast.Src, ast.ElemType);

        if (ast.Index is Constant c)
        {
            var offset = baseOffset + c.Value * elemSize;
            // STD displacement is 6-bit (max 63): the element's last byte must also fit.
            if (offset + elemSize - 1 < 64)
            {
                for (int k = 0; k < elemSize; k++) EmitSlotStore(offset + k, regs[k]);
            }
            else
            {
                for (int k = 0; k < elemSize; k++)
                    Emit("STS", $"0x{RamStart() + offset + k:X4}", regs[k]);
            }
        }
        else
        {
            // The value moves out of the way of the index, which is computed in R24:R25.
            string[] held = ["R18", "R19", "R20", "R21"];
            for (int k = 0; k < elemSize; k++) Emit("MOV", held[k], regs[k]);
            EmitComment("ArrayStore variable index via Z");
            EmitElementAddressIntoZ(ast.Index, ast.Count, elemSize, RamStart() + baseOffset);
            Emit("ST", "Z", held[0]);
            for (int k = 1; k < elemSize; k++) Emit("STD", $"Z+{k}", held[k]);
        }
    }

    // Load one byte from a bytearray pointer parameter: dst = ptr[index].
    private void CompileBytearrayLoad(BytearrayLoad bl)
    {
        // Load the 16-bit pointer into Z.
        // Prefer register-allocated location (higher priority than stack).
        if (_regLayout.TryGetValue(bl.PtrName, out string? baseRegL) && baseRegL != null)
        {
            Emit("MOV", "R30", baseRegL);
            Emit("MOV", "R31", GetHighReg(baseRegL));
        }
        else if (_stackLayout.TryGetValue(bl.PtrName, out int ptrOffset))
        {
            EmitSlotLoad("R30", ptrOffset);
            EmitSlotLoad("R31", ptrOffset + 1);
        }
        else
        {
            EmitComment("BytearrayLoad: pointer location unknown -- skip");
            return;
        }

        // Add index to Z, then load the byte.
        // Use ADIW for constant indices 1-63 to avoid using R16/R17 as scratch
        // (which would clobber register-allocated temporaries).
        if (bl.Index is Constant cIdx && cIdx.Value == 0)
        {
            Emit("LD", "R24", "Z");
        }
        else if (bl.Index is Constant cIdx2 && cIdx2.Value is >= 1 and <= 63)
        {
            Emit("ADIW", "R30", $"{cIdx2.Value}");
            Emit("LD", "R24", "Z");
        }
        else if (bl.Index is Constant cIdx3 && cIdx3.Value <= 255)
        {
            // Scratch in R26 (X-low) + R1 (zero reg), never the R16/R17 the linear-scan
            // allocator hands out -- so a register-allocated value survives this load.
            Emit("LDI", "R26", $"{cIdx3.Value}");
            Emit("ADD", "R30", "R26");
            Emit("ADC", "R31", "R1");
            Emit("LD", "R24", "Z");
        }
        else if (bl.Index is Constant cIdx4)
        {
            // A constant index past 255 still has to carry its high byte into the add, or
            // buffer[512] reads buffer[44]: LDI only takes an 8-bit immediate.
            Emit("LDI", "R26", $"lo8({cIdx4.Value})");
            Emit("LDI", "R27", $"hi8({cIdx4.Value})");
            Emit("ADD", "R30", "R26");
            Emit("ADC", "R31", "R27");
            Emit("LD", "R24", "Z");
        }
        else
        {
            // A 16-bit index must reach the adder as a pair: loading it as one byte and
            // adding only the carry against R1 (zero) drops the high half, so every byte
            // past 256 aliases back into the first 256 -- the same aliasing ArrayLoad's
            // NeedsWideIndex guards against, here keyed on the index's own width because a
            // pointer param carries no element count.
            bool wideIndex = GetValType(bl.Index).SizeOf() >= 2;
            LoadIntoReg(bl.Index, "R26", wideIndex ? DataType.UINT16 : DataType.UINT8);
            Emit("ADD", "R30", "R26");
            Emit("ADC", "R31", wideIndex ? "R27" : "R1");
            Emit("LD", "R24", "Z");
        }

        StoreRegInto("R24", bl.Dst, DataType.UINT8);
    }

    // Store one byte to a bytearray pointer parameter: ptr[index] = src.
    private void CompileBytearrayStore(BytearrayStore bs)
    {
        // Load source value into R18 (scratch, safe across Z setup).
        LoadIntoReg(bs.Src, "R18", DataType.UINT8);

        // Load the 16-bit pointer into Z.
        // Prefer register-allocated location (higher priority than stack).
        if (_regLayout.TryGetValue(bs.PtrName, out string? baseRegS) && baseRegS != null)
        {
            Emit("MOV", "R30", baseRegS);
            Emit("MOV", "R31", GetHighReg(baseRegS));
        }
        else if (_stackLayout.TryGetValue(bs.PtrName, out int ptrOffset))
        {
            EmitSlotLoad("R30", ptrOffset);
            EmitSlotLoad("R31", ptrOffset + 1);
        }
        else
        {
            EmitComment("BytearrayStore: pointer location unknown -- skip");
            return;
        }

        // Add index to Z, then store.
        // Use ADIW for constant indices 1-63 to avoid using R16/R17 as scratch
        // (which would clobber register-allocated temporaries).
        if (bs.Index is Constant cIdx && cIdx.Value == 0)
        {
            Emit("ST", "Z", "R18");
        }
        else if (bs.Index is Constant cIdx2 && cIdx2.Value is >= 1 and <= 63)
        {
            Emit("ADIW", "R30", $"{cIdx2.Value}");
            Emit("ST", "Z", "R18");
        }
        else if (bs.Index is Constant cIdx3 && cIdx3.Value <= 255)
        {
            // Scratch in R26 (X-low) + R1 (zero reg), never the R16/R17 the linear-scan
            // allocator hands out -- so a register-allocated value survives this store.
            Emit("LDI", "R26", $"{cIdx3.Value}");
            Emit("ADD", "R30", "R26");
            Emit("ADC", "R31", "R1");
            Emit("ST", "Z", "R18");
        }
        else if (bs.Index is Constant cIdx4)
        {
            // Same as the load side: a constant index past 255 needs its high byte added
            // to ZH, or the store wraps back onto the first 256 bytes.
            Emit("LDI", "R26", $"lo8({cIdx4.Value})");
            Emit("LDI", "R27", $"hi8({cIdx4.Value})");
            Emit("ADD", "R30", "R26");
            Emit("ADC", "R31", "R27");
            Emit("ST", "Z", "R18");
        }
        else
        {
            // Same wide-index fix as the load side: a 16-bit index keeps its high byte in
            // R27, or stores past offset 255 wrap back onto the first 256 bytes.
            bool wideIndex = GetValType(bs.Index).SizeOf() >= 2;
            LoadIntoReg(bs.Index, "R26", wideIndex ? DataType.UINT16 : DataType.UINT8);
            Emit("ADD", "R30", "R26");
            Emit("ADC", "R31", wideIndex ? "R27" : "R1");
            Emit("ST", "Z", "R18");
        }
    }

    private static readonly Regex _asmInterpPattern =
        new(@"\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

    // Replace {varname} placeholders in an asm() string with the actual .equ symbol
    // emitted for that Python variable. _stackLayout keys use the mangled form that is
    // already the asm symbol name: module prefix + "_" + varname (e.g. "rtos__cur_task").
    // Function names use the same scheme: "rtos__systick". We find the variable by looking
    // for a key that ends with the identifier and whose prefix is a prefix of the current
    // function name. If not found the placeholder is left unchanged (asm label, etc.).
    private string InterpolateAsmSymbols(string code)
    {
        var funcName = _currentFunction?.Name ?? "";

        return _asmInterpPattern.Replace(code, m =>
        {
            var id = m.Groups[1].Value;

            // 1. Bare lookup — main-module globals have no prefix in key
            if (_stackLayout.ContainsKey(id))
                return id;
            if (_regLayout.ContainsKey(id))
                throw new InvalidOperationException(
                    $"asm() interpolation: '{id}' is register-allocated; use a Python local to copy it first");

            // 2. Prefixed lookup — key = modulePrefix + id, e.g. "rtos_" + "_cur_task"
            //    The module prefix of the current function is the part of funcName before
            //    the function's own name, i.e. the prefix shared with the variable key.
            string? moduleMatch = null;
            string? crossModuleMatch = null;
            bool crossModuleAmbiguous = false;

            foreach (var key in _stackLayout.Keys)
            {
                if (!key.EndsWith(id, StringComparison.Ordinal)) continue;
                if (key.Length == id.Length) continue; // bare — already handled above

                var prefix = key.Substring(0, key.Length - id.Length); // e.g. "rtos_"
                if (funcName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    moduleMatch = key;
                    break; // module match takes priority
                }
                if (crossModuleMatch == null)
                    crossModuleMatch = key;
                else
                    crossModuleAmbiguous = true;
            }

            if (moduleMatch != null)
                return moduleMatch;

            // Also check regLayout for same-module variables (give clear error)
            foreach (var key in _regLayout.Keys)
            {
                if (!key.EndsWith(id, StringComparison.Ordinal)) continue;
                if (key.Length == id.Length) continue;
                var prefix = key.Substring(0, key.Length - id.Length);
                if (funcName.StartsWith(prefix, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"asm() interpolation: '{id}' is register-allocated; use a Python local to copy it first");
            }

            // 3. Unambiguous cross-module match
            if (crossModuleMatch != null && !crossModuleAmbiguous)
                return crossModuleMatch;

            // 4. Not found — leave unchanged (ASM label, forward reference, etc.)
            return m.Value;
        });
    }

    private void CompileInlineAsmWithConstraints(InlineAsm ia)
    {
        // %N constraint substitution: load operand N into scratch register R1{6+N},
        // substitute %N in the template, emit the assembly, then store back.
        // Scratch registers: %0→R16, %1→R17, %2→R18, %3→R19 (uint8 only).
        if (ia.Operands == null || ia.Operands.Count == 0) return;
        if (ia.Operands.Count > 4)
            throw new InvalidOperationException("asm() constraint: maximum 4 operands (%0–%3)");

        var scratchRegs = new[] { "R16", "R17", "R18", "R19" };

        // Load each operand into its scratch register.
        for (int i = 0; i < ia.Operands.Count; i++)
            LoadIntoReg(ia.Operands[i], scratchRegs[i], DataType.UINT8);

        // Substitute %N → RNN in the template and emit.
        var code = ia.Code;
        for (int i = ia.Operands.Count - 1; i >= 0; i--)
            code = code.Replace($"%{i}", scratchRegs[i]);
        _assembly.Add(AvrAsmLine.MakeRaw(code));

        // Store result register back into any non-constant operand.
        for (int i = 0; i < ia.Operands.Count; i++)
        {
            if (ia.Operands[i] is not Constant)
                StoreRegInto(scratchRegs[i], ia.Operands[i], DataType.UINT8);
        }
    }

    private void CompileArrayLoadFlash(ArrayLoadFlash alf)
    {
        // Load one byte from a flash-resident const[uint8[N]] table via LPM Z.
        // Table label in flash byte-address space (same as string pool labels).
        var label = "__flash_" + alf.ArrayName.Replace('.', '_');
        bool wideIndex = _flashArraySizes.TryGetValue(alf.ArrayName, out int tableBytes)
            && tableBytes > 256;
        if (wideIndex)
        {
            // The table does not fit in eight bits of offset, so the index has to be carried as
            // a PAIR. Loading it as one byte and adding the carry against R1 (which is zero)
            // discarded the high half: every element past the first 256 bytes aliased back into
            // them, with a clean build and plausible values read from the wrong offsets.
            LoadIntoReg(alf.Index, "R24", DataType.UINT16);
            Emit("LDI", "R30", $"lo8({label})");
            Emit("LDI", "R31", $"hi8({label})");
            Emit("ADD", "R30", "R24");
            Emit("ADC", "R31", "R25");
        }
        else
        {
            LoadIntoReg(alf.Index, "R24");            // index -> R24
            Emit("LDI", "R30", $"lo8({label})");      // ZL = base byte address
            Emit("LDI", "R31", $"hi8({label})");      // ZH = base byte address
            Emit("ADD", "R30", "R24");                // Z += index (8-bit index, table <= 256 bytes)
            Emit("ADC", "R31", "R1");                 // propagate carry (R1 = 0 after MUL clears)
        }
        if (LargeFlash)
        {
            // > 64 KB flash: the table may sit above 0xFFFF, so address it via RAMPZ:Z + ELPM.
            // The index in R24 is consumed; reuse it as the byte-2 scratch. LDI doesn't touch
            // SREG, so the carry out of the Z add above is still live for the byte-2 ADC.
            Emit("LDI", "R24", $"hh8({label})");
            Emit("ADC", "R24", "R1");
            Emit("OUT", "0x3B", "R24");           // RAMPZ
            Emit("ELPM", "R24", "Z");             // load byte from far flash
        }
        else
        {
            Emit("LPM", "R24", "Z");              // load byte from flash
        }
        StoreRegInto("R24", alf.Dst, DataType.UINT8);
    }

    private void CompileFlashLoadPtr(FlashLoadPtr flp)
    {
        // Dst = flash[Ptr + Index] via LPM, where Ptr is a runtime 16-bit flash byte-address
        // (e.g. a const[str] passed by reference into a non-@inline subroutine). Mirrors
        // CompileArrayLoadFlash but with a register-held base instead of a fixed label.
        LoadIntoReg(flp.Ptr, "R30", DataType.UINT16);  // Z = base flash byte-address
        // The index carries its own width: a 16-bit index into a >256-byte flash string
        // keeps its high byte in R25, or offsets past 255 wrap onto the first 256 bytes
        // (the same aliasing the BytearrayLoad wide-index path guards against).
        bool flpWide = GetValType(flp.Index).SizeOf() >= 2;
        LoadIntoReg(flp.Index, "R24", flpWide ? DataType.UINT16 : DataType.UINT8);
        Emit("ADD", "R30", "R24");                     // Z += index
        Emit("ADC", "R31", flpWide ? "R25" : "R1");    // propagate carry (R1 == 0 for 8-bit)
        Emit("LPM", "R24", "Z");                       // load byte from flash
        StoreRegInto("R24", flp.Dst, DataType.UINT8);
    }

    private void EmitFlashArrayPool(TextWriter os)
    {
        if (_flashArrayPool.Count == 0) return;
        os.WriteLine();
        os.WriteLine("; --- Flash Array Pool (LPM lookup tables, const[uint8[N]]) ---");
        foreach (var (name, bytes) in _flashArrayPool)
        {
            var label = "__flash_" + name.Replace('.', '_');
            os.WriteLine($"{label}:");
            os.WriteLine("\t.byte " + string.Join(", ", bytes));
            os.WriteLine("\t.balign 2");
        }
    }

    // -------------------------------------------------------------------------
    // GC SRAM Layout
    // Emits .equ directives for shadow stack, heap-top pointer, and heap bounds.
    // Called from Compile() when program.NeedsGc is true, after all static
    // variable .equ directives have been emitted.
    //
    // Layout immediately after static variables AND the arg-spill region, if the
    // program has one (at _stack_base + _maxStaticUsage + _argSpillBytes):
    //   _gc_ss_base       : ssBytes    (shadow-stack slots x 2 bytes each, up to 128)
    //   _gc_ss_top_addr   : 1 byte     (current shadow-stack depth)
    //   _gc_heap_top_lo   : 1 byte     (lo byte of GC heap write pointer)
    //   _gc_heap_top_hi   : 1 byte     (hi byte of GC heap write pointer)
    //   _gc_fix_dst       : 2 bytes    (dst cursor, bounds the finalized region
    //                        for the payload-pointer fixup walk)
    //   _gc_fix_src       : 2 bytes    (src cursor, bounds the unprocessed region)
    //   _heap_start       : start of GC-managed heap
    //   _heap_end         : 0x0880 (leaves ~127 bytes for hardware SP call stack)
    // -------------------------------------------------------------------------
    private void EmitGcSramLayout(int ssBytes)
    {
        // _arg_spill (if this program has one) sits at _stack_base + _maxStaticUsage,
        // _argSpillBytes long -- the GC region must start AFTER it, not at the same
        // offset. Both used to be placed at _maxStaticUsage independently, which put
        // _gc_ss_base on top of _arg_spill in any program with both (a non-inline call
        // needing more than 5 scalar argument-register pairs, and the GC heap): the
        // first byte an argument spilled past its 6th slot landed on was the shadow
        // stack's own base, corrupting it silently whenever both were live at once.
        int ssBase = _maxStaticUsage + _argSpillBytes;   // offset from _stack_base
        int ssTopAddr = ssBase + ssBytes;   // 1 byte after the shadow stack
        int heapTopLo = ssTopAddr + 1;
        int heapTopHi = heapTopLo + 1;
        int fixDstLo = heapTopHi + 1;
        int fixSrcLo = fixDstLo + 2;
        int heapStart = fixSrcLo + 2;

        EmitRaw($"; --- GC Runtime SRAM Layout ---");
        EmitRaw($".equ _gc_ss_base,     _stack_base + {ssBase}");
        EmitRaw($".equ _gc_ss_top_addr, _stack_base + {ssTopAddr}");
        EmitRaw($".equ _gc_heap_top_lo, _stack_base + {heapTopLo}");
        EmitRaw($".equ _gc_heap_top_hi, _stack_base + {heapTopHi}");
        EmitRaw($".equ _gc_fix_dst_lo,  _stack_base + {fixDstLo}");
        EmitRaw($".equ _gc_fix_dst_hi,  _stack_base + {fixDstLo + 1}");
        EmitRaw($".equ _gc_fix_src_lo,  _stack_base + {fixSrcLo}");
        EmitRaw($".equ _gc_fix_src_hi,  _stack_base + {fixSrcLo + 1}");
        EmitRaw($".equ _heap_start,     _stack_base + {heapStart}");
        EmitRaw($".equ _heap_end,       0x08D0");
        EmitRaw($"; Shadow stack: {ssBase}..{ssBase + ssBytes - 1} ({ssBytes} bytes)");
        EmitRaw($"; GC heap: {heapStart}..0x07FF (~{0x0880 - (0x0100 + heapStart)} bytes available)");
        EmitRaw("");
    }

    // -------------------------------------------------------------------------
    // GC Instruction Handlers
    // -------------------------------------------------------------------------

    // GcAlloc: call gc_alloc(size); store result GC_REF in Dst.
    // size is passed in R24 (lo) : R25 (hi) per AVR calling convention.
    // Result user_ptr is returned in R24:R25.
    private void CompileGcAlloc(GcAlloc ga)
    {
        EmitComment(ga.Refs ? "gc_alloc_refs" : "gc_alloc");
        LoadIntoReg(ga.Size, "R24", DataType.UINT16);   // load size lo into R24 (hi stays R25)
        CLR_R25IfNeeded(ga.Size);                        // R25 = 0 for 1-byte sizes
        // Refs payloads (list[list[T]]) get the ref-bearing header flag so the
        // collector traces and relocates the pointers inside them.
        _clobberingCallTargets.Add(ga.Refs ? "gc_alloc_refs" : "gc_alloc");
        Emit("CALL", ga.Refs ? "gc_alloc_refs" : "gc_alloc");
        StoreRegInto("R24", ga.Dst, DataType.GC_REF);   // store returned user_ptr (R24:R25)
    }

    // Ensure R25 = 0 when the size operand is an 8-bit constant or UINT8 variable.
    private void CLR_R25IfNeeded(Val sizeVal)
    {
        bool is8bit = sizeVal switch
        {
            Constant c   => c.Value >= 0 && c.Value <= 255,
            Variable v   => v.Type is DataType.UINT8 or DataType.INT8,
            Temporary t  => t.Type is DataType.UINT8 or DataType.INT8,
            _            => false
        };
        if (is8bit) Emit("CLR", "R25");
    }

    private static void EmitExnRuntime(TextWriter os, HashSet<int> usedCodes, string chip,
                                       DeviceConfig cfg, bool emitTail = false)
    {
        os.WriteLine("; ── Exception runtime ──────────────────────────────────────────────────────");
        var codes = usedCodes.OrderBy(x => x).ToList();
        bool hasUart = chip is "atmega328p" or "atmega328" or "atmega168p" or "atmega168"
                              or "atmega88p" or "atmega88" or "atmega48p" or "atmega48"
                              or "atmega2560" or "atmega32u4";
        if (codes.Count == 0 || !hasUart)
        {
            os.WriteLine("__pymcu_unhandled_exn:");
            os.WriteLine("    cli");
            os.WriteLine("    rjmp .-2");
            os.WriteLine();
            return;
        }
        // atmega32u4/16u4 have no USART0; their only UART is USART1 (UCSR1A/B = 0xC8/0xC9,
        // UDR1 = 0xCE). All other UART parts here use the 328p-compatible USART0 map.
        bool is32u4 = chip is "atmega32u4" or "atmega16u4";
        string ucsrA = is32u4 ? "0xC8" : "0xC0";   // UDRE bit 5
        string ucsrB = is32u4 ? "0xC9" : "0xC1";   // TXEN bit 3
        string ucsrC = is32u4 ? "0xCA" : "0xC2";
        string ubrrH = is32u4 ? "0xCD" : "0xC5";
        string ubrrL = is32u4 ? "0xCC" : "0xC4";
        string udr   = is32u4 ? "0xCE" : "0xC6";
        foreach (int code in codes)
        {
            os.WriteLine($"__exn_str_{code}:");
            // When __pymcu_exn_tail is linked, the type name is followed by ": <msg>" and
            // the CRLF comes from the tail; without it the table carries the CRLF itself
            // and the report is the bare `E:<Type>` it always was.
            os.WriteLine($"    .byte {ExnAsciiBytes(code, withCrlf: !emitTail)}");
        }
        os.WriteLine("    .balign 2");
        os.WriteLine();
        os.WriteLine("__pymcu_unhandled_exn:");
        os.WriteLine($"    lds   R16, {ucsrB}");
        // TXEN CLEAR used to mean "halt without a word" (#340), and that is the silent stop the
        // limitations page promises never happens, wearing another hat: UART0 is only set up
        // when the driver sees `print(` or an explicit `UART(`, so a program that raises and
        // never prints wrote `E:<Type>` into a transmitter that was off.
        //
        // The transmitter is now turned on HERE, by this path, at the rate `[tool.pymcu]
        // stdout_baud` names. The test stays: a program that owns the UART reaches this with
        // TXEN already set and its own baud already programmed, and reprogramming UBRR under a
        // live 9600 stream would garble the bytes it is in the middle of sending.
        //
        // And when the program is known to set the UART up, none of this is emitted at all, so
        // an image that prints is byte for byte the image it was.
        if (cfg.UartOwnedByProgram)
        {
            os.WriteLine("    sbrs  R16, 3");
            os.WriteLine("    rjmp  __exn_halt");
        }
        else
        {
            (int ubrr, int ucsrAVal) = UartSetup(cfg.Frequency, cfg.StdoutBaud);
            os.WriteLine("    sbrc  R16, 3");
            os.WriteLine("    rjmp  __exn_tx_ready");
            os.WriteLine($"    ldi   R16, {ucsrAVal}");
            os.WriteLine($"    sts   {ucsrA}, R16");
            os.WriteLine($"    ldi   R16, {(ubrr >> 8) & 0xFF}");
            os.WriteLine($"    sts   {ubrrH}, R16");
            os.WriteLine($"    ldi   R16, {ubrr & 0xFF}");
            os.WriteLine($"    sts   {ubrrL}, R16");
            os.WriteLine("    ldi   R16, 0x06");            // 8N1, the stdout frame
            os.WriteLine($"    sts   {ucsrC}, R16");
            os.WriteLine("    ldi   R16, 0x08");            // TXEN only: this path never reads
            os.WriteLine($"    sts   {ucsrB}, R16");
            os.WriteLine("__exn_tx_ready:");
        }
        if (codes.Count == 1)
        {
            int code = codes[0];
            os.WriteLine($"    ldi   R30, lo8(__exn_str_{code})");
            os.WriteLine($"    ldi   R31, hi8(__exn_str_{code})");
        }
        else
        {
            foreach (int code in codes)
            {
                os.WriteLine($"    cpi   R22, {code}");
                os.WriteLine($"    breq  __exn_load_{code}");
            }
            os.WriteLine("    rjmp  __exn_halt");
            for (int i = 0; i < codes.Count; i++)
            {
                int code = codes[i];
                os.WriteLine($"__exn_load_{code}:");
                os.WriteLine($"    ldi   R30, lo8(__exn_str_{code})");
                os.WriteLine($"    ldi   R31, hi8(__exn_str_{code})");
                if (i < codes.Count - 1)
                    os.WriteLine("    rjmp  __exn_print_loop");
            }
        }
        os.WriteLine("__exn_print_loop:");
        os.WriteLine("    lpm   R16, Z+");
        os.WriteLine("    tst   R16");
        os.WriteLine(emitTail ? "    breq  __exn_tail" : "    breq  __exn_halt");
        os.WriteLine("__exn_wait_udre:");
        os.WriteLine($"    lds   R17, {ucsrA}");
        os.WriteLine("    sbrs  R17, 5");
        os.WriteLine("    rjmp  __exn_wait_udre");
        os.WriteLine($"    sts   {udr}, R16");
        os.WriteLine("    rjmp  __exn_print_loop");
        if (emitTail)
        {
            // Type name printed; append ": <msg>" + CRLF (or just the CRLF when the
            // raise carried no message) through the synthesized tail, then park.
            os.WriteLine("__exn_tail:");
            os.WriteLine("    call  __pymcu_exn_tail");
        }
        os.WriteLine("__exn_halt:");
        os.WriteLine("    cli");
        os.WriteLine("    rjmp  .-2");
        os.WriteLine();
    }

    /// <summary>
    /// The UBRR divisor and the UCSRA value for a baud rate, by the SAME rule the stdlib's
    /// `uart_init` uses (lib/src/pymcu/hal/avr/uart/avr.py).
    ///
    /// Double speed is chosen exactly when the normal-speed divisor loses more than half a
    /// step, which at 16 MHz is what puts 115200 on UBRR=16 with U2X rather than UBRR=8 without
    /// it -- a 3.5% error the receiver rejects. Two spellings of the same arithmetic would be
    /// two answers the day one of them is corrected, so this one mirrors the stdlib line for
    /// line.
    /// </summary>
    private static (int Ubrr, int UcsrA) UartSetup(ulong freq, int baud)
    {
        if (baud <= 0) baud = 115200;
        long f = (long)freq;
        long b = baud;
        bool doubleSpeed = f * 2 / (16 * b) - f / (16 * b) * 2 != 0;
        long ubrr = doubleSpeed
            ? (f + 4 * b) / (8 * b) - 1
            : (f + 8 * b) / (16 * b) - 1;
        if (ubrr < 0) ubrr = 0;
        if (ubrr > 0xFFF) ubrr = 0xFFF;
        return ((int)ubrr, doubleSpeed ? 0x02 : 0x00);
    }

    // ── Symbol shortening (release builds) ───────────────────────────────────────────────────────
    // Generates a deterministic short name for a generated symbol when it exceeds 24 characters.
    // Strategy: strip up to and including the last __ separator (Python private-name convention).
    // Fallback: FNV-1a 32-bit hash prefixed with _s for names without __ or that still collide.
    private static string MakeShortSymbol(string name)
    {
        if (name.Length <= 24) return name;
        // Try the tail after each __ separator, rightmost first. A tail that does not
        // start with a letter or '_' is not a valid assembler symbol (unrolled element
        // names end in __N, e.g. "..._coeff__0" would shorten to "0"), so keep walking
        // back to an earlier separator until a usable tail appears.
        int dunder = name.LastIndexOf("__");
        while (dunder >= 0 && dunder + 2 < name.Length)
        {
            string tail = name[(dunder + 2)..];
            if (tail.Length <= 24 && (char.IsLetter(tail[0]) || tail[0] == '_'))
                return tail;
            dunder = dunder == 0 ? -1 : name.LastIndexOf("__", dunder - 1);
        }
        uint h = 2166136261u;
        foreach (char c in name) { h ^= (byte)c; h *= 16777619u; }
        return $"_s{h:x8}";
    }

    /// <summary>
    /// Replace an assembler symbol as a whole token. <see cref="string.Replace(string,string)"/>
    /// is a substring edit, so shortening <c>foo_coeff</c> inside <c>.equ foo_coeff__0</c>
    /// left a bare <c>__0</c> or, with a digit tail, <c>.equ 0</c>.
    /// </summary>
    private static string ReplaceAsmSymbol(string content, string full, string sh)
    {
        if (string.IsNullOrEmpty(full) || content.IndexOf(full, StringComparison.Ordinal) < 0)
            return content;
        return Regex.Replace(content, @"(?<![A-Za-z0-9_])" + Regex.Escape(full) + @"(?![A-Za-z0-9_])",
                             sh.Replace("$", "$$"));
    }

    // Builds a full-name → short-name map for all long symbols and applies it to _assembly in-place.
    private void ApplySymbolShortening(ProgramIR program)
    {
        // Collect all long generated names: function labels + SRAM variable names.
        var longNames = new HashSet<string>();
        foreach (var fn in program.Functions)
            if (fn.Name.Length > 24) longNames.Add(fn.Name);
        foreach (var key in _stackLayout.Keys)
        {
            var underscored = AsmSymbol(key);
            if (underscored.Length > 24) longNames.Add(underscored);
        }

        // Build the map with collision resolution.
        var map = new Dictionary<string, string>();
        var used = new HashSet<string>();
        foreach (var name in longNames.OrderByDescending(n => n.Length))
        {
            string candidate = MakeShortSymbol(name);
            int n = 0;
            while (used.Contains(candidate))
                candidate = $"{MakeShortSymbol(name)}_{++n}";
            map[name] = candidate;
            used.Add(candidate);
        }
        if (map.Count == 0) return;

        // Sort by key length descending to avoid partial-match replacements.
        var pairs = map.OrderByDescending(kv => kv.Key.Length).ToList();

        foreach (var line in _assembly)
        {
            switch (line.Type)
            {
                case AvrAsmLine.LineType.Label:
                    foreach (var (full, sh) in pairs)
                        if (line.LabelText == full) { line.LabelText = sh; break; }
                    break;
                case AvrAsmLine.LineType.Instruction:
                    foreach (var (full, sh) in pairs)
                    {
                        if (line.Op1 == full) line.Op1 = sh;
                        if (line.Op2 == full) line.Op2 = sh;
                    }
                    break;
                case AvrAsmLine.LineType.Raw:
                    foreach (var (full, sh) in pairs)
                        line.Content = ReplaceAsmSymbol(line.Content, full, sh);
                    break;
            }
        }

        // The peephole runs after this and matches call targets by the text it sees.
        foreach (var (full, sh) in pairs)
            if (_clobberingCallTargets.Contains(full)) _clobberingCallTargets.Add(sh);
    }

    // Returns true when varName appears as a source (read) operand in any instruction.
    // Used to skip dead parameter-store prologues for pure-asm functions.
    private static bool IsVariableReadInBody(string varName, List<Instruction> body)
    {
        static bool IsV(string n, Val v) => v is Variable vr && vr.Name == n;
        foreach (var instr in body)
        {
            bool hit = instr switch
            {
                Copy c              => IsV(varName, c.Src),
                Binary b            => IsV(varName, b.Src1) || IsV(varName, b.Src2),
                Unary u             => IsV(varName, u.Src),
                Return r            => IsV(varName, r.Value),
                Call c              => c.Args.Any(a => IsV(varName, a)),
                JumpIfZero z        => IsV(varName, z.Condition),
                JumpIfNotZero nz    => IsV(varName, nz.Condition),
                JumpIfEqual e       => IsV(varName, e.Src1) || IsV(varName, e.Src2),
                JumpIfNotEqual ne   => IsV(varName, ne.Src1) || IsV(varName, ne.Src2),
                JumpIfLessThan lt   => IsV(varName, lt.Src1) || IsV(varName, lt.Src2),
                JumpIfLessOrEqual le=> IsV(varName, le.Src1) || IsV(varName, le.Src2),
                JumpIfGreaterThan gt=> IsV(varName, gt.Src1) || IsV(varName, gt.Src2),
                JumpIfGreaterOrEqual ge => IsV(varName, ge.Src1) || IsV(varName, ge.Src2),
                JumpIfBitSet jbs    => IsV(varName, jbs.Source),
                JumpIfBitClear jbc  => IsV(varName, jbc.Source),
                BitSet bs           => IsV(varName, bs.Target),
                BitClear bc         => IsV(varName, bc.Target),
                BitWrite bw         => IsV(varName, bw.Target) || IsV(varName, bw.Src),
                BitCheck bk         => IsV(varName, bk.Source),
                AugAssign aa        => IsV(varName, aa.Target) || IsV(varName, aa.Operand),
                ArrayLoad al        => IsV(varName, al.Index),
                ArrayStore ast      => IsV(varName, ast.Index) || IsV(varName, ast.Src),
                ArrayLoadFlash alf  => IsV(varName, alf.Index),
                FlashLoadPtr flp    => IsV(varName, flp.Ptr) || IsV(varName, flp.Index),
                BytearrayLoad bl    => bl.PtrName == varName || IsV(varName, bl.Index),
                BytearrayStore bst  => bst.PtrName == varName || IsV(varName, bst.Index) || IsV(varName, bst.Src),
                LoadIndirect li     => IsV(varName, li.SrcPtr),
                StoreIndirect si    => IsV(varName, si.Src) || IsV(varName, si.DstPtr),
                Bitcast bt          => IsV(varName, bt.Src),
                IndirectCall ic     => IsV(varName, ic.FuncAddr) || ic.Args.Any(a => IsV(varName, a)),
                VirtualCall vc      => IsV(varName, vc.Self) || vc.Args.Any(a => IsV(varName, a)),
                InlineAsm ia        => ia.Operands?.Any(a => IsV(varName, a)) ?? false,
                SignalError se      => IsV(varName, se.Code),
                GcAlloc ga          => IsV(varName, ga.Size),
                _                   => false,
            };
            if (hit) return true;
        }
        return false;
    }

    // Derived from the shared list rather than copied. This was a hand-written switch that
    // stopped at 5, so an uncaught ZeroDivisionError -- code 6, in that list since before this
    // file was touched -- printed "E:Exception6" (PyMCU#260). The other backend had the same
    // switch with the same omission, which is exactly what BuiltinExceptionNames' own docstring
    // predicted would happen to a second copy. Deriving is what stops there being a third.
    private static string ExnCodeName(int code) =>
        PyMCU.Common.BuiltinExceptionNames.TryGetName(code, out var name)
            ? name
            : $"Exception{code}";

    private static string ExnAsciiBytes(int code, bool withCrlf = true)
    {
        string name = ExnCodeName(code);
        var bytes = new List<int> { 'E', ':' };
        foreach (char ch in name) bytes.Add(ch);
        if (withCrlf)
        {
            bytes.Add(13);
            bytes.Add(10);
        }
        bytes.Add(0);
        return string.Join(", ", bytes);
    }

    // Emit the gc_runtime.S content (embedded resource) into the output .asm file.
    private void EmitGcRuntime(TextWriter os)
    {
        os.WriteLine();
        os.WriteLine("; --- PyMCU GC Runtime (gc_runtime.S) ---");
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("gc_runtime.S")
            ?? throw new Exception("gc_runtime.S embedded resource not found in assembly");
        using var reader = new System.IO.StreamReader(stream);
        var text = reader.ReadToEnd();
        if (!HasJmpCall())
            text = System.Text.RegularExpressions.Regex.Replace(
                text, @"^(\s*)(CALL|JMP)\b", "$1R$2",
                System.Text.RegularExpressions.RegexOptions.Multiline);

        // Ref-payload support (list[list[T]]) costs ~250 bytes of runtime. A
        // program that never builds a ref-bearing payload can neither flag nor
        // trace one, so drop the @@REFS@@ regions. Every site that named
        // _gc_trace_refs or _gc_update_heap sits inside a region itself, so
        // nothing references either routine once the strip runs.
        if (!_usesRefPayloads)
        {
            text = System.Text.RegularExpressions.Regex.Replace(
                text, @"(?ms)^; @@REFS-BEGIN@@\n.*?^; @@REFS-END@@\n", "");
        }
        // _gc_ss_push is called only by emitted code; a program whose GC_REFs
        // are all startup seeds has no push sites, so drop the helper.
        if (_gcPushSites == 0)
        {
            text = System.Text.RegularExpressions.Regex.Replace(
                text, @"(?ms)^; @@SSPUSH-BEGIN@@\n.*?^; @@SSPUSH-END@@\n", "");
        }
        os.Write(text);
    }

    // GcRoot: push the SRAM address of the GC_REF variable onto the shadow stack.
    // After the push, the shadow stack depth (_gc_ss_top_addr) is incremented.
    // The shadow-stack entry holds the absolute SRAM address of the local variable
    // so the GC can load and update the GC_REF value stored there.
    private void CompileGcRoot(GcRoot gr)
    {
        string varName = gr.Var switch
        {
            Variable v  => v.Name,
            Temporary t => t.Name,
            _           => throw new Exception("GcRoot: expected Variable or Temporary")
        };

        int sramAddr = GetGcRefSramAddr(varName);
        EmitShadowStackPush(sramAddr, varName);
    }

    // Push the SRAM address of a GC_REF slot onto the shadow stack and bump the
    // depth counter. Shared by per-function GcRoot sites. The push runs through
    // the _gc_ss_push helper in gc_runtime.S: 6 bytes per site instead of ~28
    // bytes of inline sequence (the helper is stripped when nothing calls it).
    private void EmitShadowStackPush(int sramAddr, string varName)
    {
        EmitComment($"gc_root push: {varName} @ 0x{sramAddr:X4}");
        _gcPushSites++;
        Emit("LDI",  "R24", $"lo8(0x{sramAddr:X4})");
        Emit("LDI",  "R25", $"hi8(0x{sramAddr:X4})");
        _clobberingCallTargets.Add("_gc_ss_push");
        Emit("CALL", "_gc_ss_push");
    }

    // GcUnroot: pop one entry from the shadow stack (decrement depth counter).
    private void CompileGcUnroot(GcUnroot gu)
    {
        EmitComment($"gc_unroot pop: {(gu.Var is Variable v ? v.Name : ((Temporary)gu.Var).Name)}");
        Emit("LDS", "R16", "_gc_ss_top_addr");
        Emit("DEC", "R16");
        Emit("STS", "_gc_ss_top_addr", "R16");
    }

    // Resolve the absolute SRAM address of a GC_REF local variable.
    private int GetGcRefSramAddr(string varName)
    {
        if (_stackLayout.TryGetValue(varName, out int offset))
            return RamStart() + offset;
        throw new Exception($"GcRoot: variable '{varName}' not found in stack layout");
    }

    // ── Symbol map (--emit-symbols) ───────────────────────────────────────────

    /// <summary>
    /// When set, a symbols JSON file is written to this path after compilation.
    /// Format: [{"Name":"main","WordAddr":4}, ...]
    /// </summary>
    public string? EmitSymbolsPath { get; set; }

    // ── Block map (--emit-blockmap) ─────────────────────────────────────────

    /// <summary>
    /// When set, a block map JSON file is written to this path after compilation.
    /// Records every MIR Label and function/subroutine entry ({Function, Label,
    /// Entry, WordAddr}) and every IR conditional jump ({Id, Function, Sym, Taken,
    /// Fallthrough, WordAddr}). WordAddr is null in this file: -mrelax and the
    /// assembler decide final addresses, so the driver resolves them from the
    /// linked ELF before the profiler consumes the map.
    /// </summary>
    public string? EmitBlockMapPath { get; set; }

    /// <summary>
    /// When set, the profile JSON produced by `pymcu profile --pgo` orders the
    /// R2-R15 named-variable homes by dynamic use: each IR use counts the
    /// profiled execution count of the MIR block that contains it, replacing
    /// the static use count in AvrRegisterAllocator's sort. Only the ORDER of
    /// homes changes; eligibility rules are untouched.
    /// </summary>
    public string? ProfilePath { get; set; }

    /// <summary>
    /// One line describing what --profile did in the last Compile (applied with
    /// N block counts, or ignored with the reason), for the CLI to surface.
    /// Null when no profile was given.
    /// </summary>
    public string? ProfileReport { get; private set; }

    // Reads --profile into block label -> execution count. An unreadable,
    // wrong-version or foreign (no shared block names) profile degrades to the
    // static order: the profile is a hint, never a build blocker.
    private IReadOnlyDictionary<string, ulong>? LoadProfileCounts(ProgramIR program)
    {
        ProfileReport = null;
        if (string.IsNullOrEmpty(ProfilePath)) return null;
        var profile = AvrPgoProfile.Load(ProfilePath);
        if (profile == null)
        {
            ProfileReport = $"register priority: could not read profile '{ProfilePath}' -- static order";
            return null;
        }
        if (!profile.MatchesProgram(program))
        {
            ProfileReport = $"register priority: profile '{ProfilePath}' shares no block names with this program -- static order";
            return null;
        }
        var counts = profile.Blocks.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
        ProfileReport = $"register priority: ordered by profile ({counts.Count} block counts)";
        return counts;
    }

    private void RecordBlockMapBoundary(string function, string label, bool entry)
    {
        if (EmitBlockMapPath == null) return;
        _pgoBlocks.Add((function, label, entry, _pgoSeq++));
    }

    // Marks the head of a conditional jump's emitted sequence. Emitting before
    // dispatch covers every lowering -- EmitBranch pairs, the SBIC/SBIS+ RJMP
    // fast paths, and comparisons folded to nothing -- so the marker's resolved
    // address is where the jump's code begins. The marker goes in as a COMMENT,
    // not a label: a label line is a hard barrier to every peephole pattern
    // (any label is a potential jump target), which cost real bytes -- +216 B
    // on fixtures/yield-from alone. Comments ride through the peephole inertly
    // and are turned into labels on the optimized list (see Compile), so the
    // sym still reaches the ELF symtab at its final position.
    private void EmitPgoBranchMarker(string taken)
    {
        if (EmitBlockMapPath == null) return;
        var sym = $"_pgob_{_pgoBranchCounter++}";
        EmitComment(sym);
        _pgoBranches.Add((_pgoBranchCounter - 1, _pgoContainer, sym, taken, _pgoSeq++));
    }

    private void WriteBlockMapIfRequested()
    {
        if (string.IsNullOrEmpty(EmitBlockMapPath)) return;

        // Fallthrough of a recorded jump is the next block boundary emitted in
        // the same container -- the IR block owning the instruction the
        // not-taken path runs into.
        var blocks = _pgoBlocks
            .Select(b => new BlockMapEntry(b.Function, b.Label, b.Entry, null))
            .ToList();
        var branches = _pgoBranches
            .Select(br => new BlockMapBranch(
                br.Id, br.Function, br.Sym, br.Taken,
                _pgoBlocks
                    .Where(b => b.Function == br.Function && b.Seq > br.Seq)
                    .OrderBy(b => b.Seq)
                    .Select(b => (string?)b.Label)
                    .FirstOrDefault(),
                null))
            .ToList();
        File.WriteAllText(EmitBlockMapPath,
            JsonSerializer.Serialize(new BlockMap(1, blocks, branches),
                AvrBlockMapJsonContext.Default.BlockMap));
    }

    private void WriteSymbolsIfRequested(List<AvrAsmLine> optimized, ProgramIR program)
    {
        if (string.IsNullOrEmpty(EmitSymbolsPath)) return;
        var symbols = ComputeSymbolMap(optimized, program);
        File.WriteAllText(EmitSymbolsPath,
            JsonSerializer.Serialize(symbols, AvrSymbolsJsonContext.Default.ListSymbolEntry));
    }

    private static List<SymbolEntry> ComputeSymbolMap(List<AvrAsmLine> lines, ProgramIR program)
    {
        var nonInline = program.Functions.Where(f => !f.IsInline).ToList();
        var funcNames = nonInline.Select(f => f.Name).ToHashSet();
        var funcByName = nonInline.ToDictionary(f => f.Name);

        uint word = 0;
        var result = new List<SymbolEntry>();

        foreach (var line in lines)
        {
            switch (line.Type)
            {
                case AvrAsmLine.LineType.Raw:
                    if (line.Content.StartsWith(".org ", StringComparison.Ordinal))
                    {
                        var raw = line.Content[5..].Trim();
                        word = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                            ? Convert.ToUInt32(raw[2..], 16)
                            : uint.Parse(raw);
                    }
                    else
                    {
                        // asm() blocks are emitted as Raw lines but still consume flash words.
                        // Count any Raw line that looks like an instruction (not a directive or comment).
                        word += RawLineInstructionWords(line.Content);
                    }
                    break;
                case AvrAsmLine.LineType.Label:
                    if (funcNames.Contains(line.LabelText))
                    {
                        var func = funcByName[line.LabelText];
                        var displayName = !string.IsNullOrEmpty(func.OriginalName) ? func.OriginalName : line.LabelText;
                        result.Add(new SymbolEntry(displayName, word));
                    }
                    break;
                case AvrAsmLine.LineType.Instruction:
                    word += line.Mnemonic is "CALL" or "JMP" or "LDS" or "STS" ? 2u : 1u;
                    break;
            }
        }
        return result;
    }

    // 2-word AVR instructions (by mnemonic prefix, case-insensitive).
    private static readonly HashSet<string> TwoWordMnemonics =
        new(StringComparer.OrdinalIgnoreCase) { "CALL", "JMP", "LDS", "STS" };

    private static uint RawLineInstructionWords(string content)
    {
        // Strip leading whitespace and inline comments.
        var trimmed = content.TrimStart();
        if (trimmed.Length == 0) return 0;

        // Directives start with '.' or ';' (comment), sub-labels end with ':'.
        var firstChar = trimmed[0];
        if (firstChar == '.' || firstChar == ';') return 0;

        // A local label like "_dly_o16mhz:" — no instruction words.
        var spaceIdx = trimmed.IndexOf(' ');
        var mnemonic = spaceIdx >= 0 ? trimmed[..spaceIdx] : trimmed;
        if (mnemonic.EndsWith(':')) return 0;

        // Strip trailing comment from mnemonic if needed.
        var semicolonIdx = mnemonic.IndexOf(';');
        if (semicolonIdx >= 0) mnemonic = mnemonic[..semicolonIdx].TrimEnd();

        return TwoWordMnemonics.Contains(mnemonic) ? 2u : 1u;
    }

    // ── Line map (--emit-linemap) ─────────────────────────────────────────────

    /// <summary>
    /// When set, a linemap JSON file is written to this path after compilation.
    /// Format: [{"File":"src/main.py","Line":42,"WordAddr":128}, ...]
    /// Used by the debug server to map breakpoints to flash addresses.
    /// </summary>
    public string? EmitLineMapPath { get; set; }

    /// <summary>
    /// When set, a varmap JSON file is written to this path after compilation.
    /// Format: [{"Function":"fibonacci","File":"main.py","StartLine":22,"Vars":{"a":"R4","b":"R5",...}}, ...]
    /// Used by the debugger plugin to display named variables instead of raw registers.
    /// </summary>
    public string? EmitVarMapPath { get; set; }

    private void WriteLineMapIfRequested(List<AvrAsmLine> optimized)
    {
        if (string.IsNullOrEmpty(EmitLineMapPath)) return;
        var entries = ComputeLineMap(optimized);
        File.WriteAllText(EmitLineMapPath,
            JsonSerializer.Serialize(entries, AvrLineMapJsonContext.Default.ListLineMapEntry));
    }

    private static List<LineMapEntry> ComputeLineMap(List<AvrAsmLine> lines)
    {
        uint word = 0;
        var seen   = new HashSet<(string, int)>();
        var result = new List<LineMapEntry>();

        // Pending debug marker: set when a DebugMarker line is encountered, overridden by
        // subsequent markers before any instruction, flushed when the first real instruction
        // at the current word is reached. This ensures loop headers that generate only a
        // label (e.g. "while True:") never create a spurious entry that collides with the
        // first body instruction; only the innermost/last marker wins.
        (string file, int line)? pending = null;

        void Flush()
        {
            if (pending is not (var f, var l)) return;
            if (seen.Add((f, l))) result.Add(new LineMapEntry(f, l, word));
            pending = null;
        }

        foreach (var asmLine in lines)
        {
            switch (asmLine.Type)
            {
                case AvrAsmLine.LineType.Raw:
                    if (asmLine.Content.StartsWith(".org ", StringComparison.Ordinal))
                    {
                        var raw = asmLine.Content[5..].Trim();
                        word = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                            ? Convert.ToUInt32(raw[2..], 16)
                            : uint.Parse(raw);
                    }
                    else
                    {
                        var w = CountRawWords(asmLine.Content);
                        if (w > 0) { Flush(); word += w; }
                    }
                    break;

                case AvrAsmLine.LineType.DebugMarker:
                    // Later markers override earlier ones at the same word position.
                    pending = (asmLine.DebugFile, asmLine.DebugLine);
                    break;

                case AvrAsmLine.LineType.Instruction:
                    Flush();
                    word += asmLine.Mnemonic is "CALL" or "JMP" or "LDS" or "STS" ? 2u : 1u;
                    break;
            }
        }
        return result;
    }

    // Counts AVR word(s) consumed by a single Raw assembly line.
    // Used by ComputeLineMap to account for inline asm bodies (asm() calls)
    // that are emitted as Raw lines instead of Instruction lines.
    private static uint CountRawWords(string content)
    {
        var trimmed = content.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '.' || trimmed[0] == ';')
            return 0;
        // Strip optional "label:" prefix to isolate the instruction part.
        var colonIdx = trimmed.IndexOf(':');
        var instruction = colonIdx >= 0 ? trimmed[(colonIdx + 1)..].TrimStart() : trimmed;
        if (instruction.Length == 0) return 0;
        var spaceIdx = instruction.IndexOfAny(new[] { ' ', '\t' });
        var mnemonic = spaceIdx < 0 ? instruction : instruction[..spaceIdx];
        if (mnemonic.Length == 0 || !char.IsLetter(mnemonic[0])) return 0;
        return string.Equals(mnemonic, "CALL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mnemonic, "JMP",  StringComparison.OrdinalIgnoreCase)
            || string.Equals(mnemonic, "LDS",  StringComparison.OrdinalIgnoreCase)
            || string.Equals(mnemonic, "STS",  StringComparison.OrdinalIgnoreCase)
            ? 2u : 1u;
    }

    private void WriteVarMapIfRequested(ProgramIR program)
    {
        if (string.IsNullOrEmpty(EmitVarMapPath)) return;
        var entries = new List<VarMapEntry>();

        foreach (var func in program.Functions.Where(f => !f.IsInline))
        {
            var firstDebug = func.Body
                .OfType<DebugLine>()
                .FirstOrDefault(d => !d.IsInline && !string.IsNullOrEmpty(d.SourceFile));
            if (firstDebug is null) continue;

            var prefix       = func.Name + ".";
            var vars         = new Dictionary<string, string>(StringComparer.Ordinal);
            var varLines     = new Dictionary<string, int>(StringComparer.Ordinal);
            var stackVars    = new Dictionary<string, int>(StringComparer.Ordinal);
            var stackVarLines = new Dictionary<string, int>(StringComparer.Ordinal);
            int curLine      = firstDebug.Line;

            // --- Parameters: live from function entry. Use startLine as their VarLines
            //     entry so the debugger shows them immediately when entering the function.
            foreach (var pname in func.Params)
            {
                if (!pname.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (_regLayout.TryGetValue(pname, out var pReg))
                {
                    vars.TryAdd(pname, pReg);
                    varLines.TryAdd(pname, firstDebug.Line);
                }
                else if (_stackLayout.TryGetValue(pname, out int pOff))
                {
                    stackVars.TryAdd(pname, RamStart() + pOff);
                    stackVarLines.TryAdd(pname, firstDebug.Line);
                }
            }

            // --- Locals: discovered when they first appear as an instruction destination.
            foreach (var instr in func.Body)
            {
                if (instr is DebugLine dl && !dl.IsInline && dl.Line > 0)
                    curLine = dl.Line;

                IEnumerable<Val> dsts = instr switch
                {
                    Binary b         => [b.Dst],
                    Copy c           => [c.Dst],
                    Unary u          => [u.Dst],
                    Call cl          => [cl.Dst],
                    LoadIndirect li  => [li.Dst],
                    BitCheck bc      => [bc.Dst],
                    ArrayLoad al     => [al.Dst],
                    BytearrayLoad bl => [bl.Dst],
                    _                => []
                };
                foreach (var v in dsts)
                {
                    if (v is not Variable vv) continue;
                    // Only include variables that belong to this function (not call-argument
                    // staging writes like "count_bits.v = main.n" appearing in main's body).
                    if (!vv.Name.StartsWith(prefix, StringComparison.Ordinal)) continue;

                    if (_regLayout.TryGetValue(vv.Name, out var reg))
                    {
                        vars.TryAdd(vv.Name, reg);
                        varLines.TryAdd(vv.Name, curLine);
                    }
                    else if (_stackLayout.TryGetValue(vv.Name, out int off))
                    {
                        stackVars.TryAdd(vv.Name, RamStart() + off);
                        stackVarLines.TryAdd(vv.Name, curLine);
                    }
                }
            }

            // Emit an entry for every function that has a source location, even when all
            // variables are stack-spilled. Without this, functions like fibonacci (whose
            // locals all fall below the register-allocation threshold) are invisible to the
            // debugger entirely, which prevents the scope from even appearing.
            var paramNames = func.Params
                .Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();
            entries.Add(new VarMapEntry(
                func.Name, firstDebug.SourceFile, firstDebug.Line,
                vars, varLines,
                stackVars.Count > 0 ? stackVars : null,
                stackVarLines.Count > 0 ? stackVarLines : null,
                paramNames.Count > 0 ? paramNames : null));
        }

        File.WriteAllText(EmitVarMapPath,
            JsonSerializer.Serialize(entries, AvrVarMapJsonContext.Default.ListVarMapEntry));
    }

    // -------------------------------------------------------------------------
    // T-flag error propagation (ABI interna PyMCU — reemplaza SJLJ)
    // -------------------------------------------------------------------------

    // SignalError — el callee está propagando un error al caller.
    // Emite SET: pone el T flag del SREG a 1.
    // El error code se guarda en R22 para que el dispatch en el catch site pueda
    // discriminar el tipo; R22 no es el error "carrier" (ese es T), sino el payload.
    private void CompileSignalError(SignalError se)
    {
        // Load the error code into R22 so the catch dispatcher can identify the type.
        if (se.Code is not Constant { Value: 0 })
            LoadIntoReg(se.Code, "R22", DataType.UINT8);

        if (se.CatchLabel != null)
        {
            // Local raise: the `raise` is lexically inside a `try` body in this same
            // function. Deliver the error code straight to the local catch dispatcher.
            // The dispatcher discriminates on R22 alone, so we neither set T (no caller
            // is involved) nor RET — we just jump. Leaving T untouched means a locally
            // caught raise can never leak an error to a later call site or the caller.
            // JMP (vs RJMP) is range-safe; the linker relaxes it to RJMP under -mrelax.
            Emit("JMP", se.CatchLabel);
            return;
        }

        Emit("SET");   // BSET 6 — T = 1 (signal error to caller)

        // SignalError is terminal: return immediately with T = 1.
        // CompileReturn injects CLT before RET for CanFail success paths — we must
        // bypass that by emitting RET directly here (without CLT) so T stays set.
        // The entry function has no caller to signal: the frontend already routes
        // raises there to __pymcu_unhandled_exn, so a bare RET in main would only
        // underflow the stack. Send it to the halt like any other main exit.
        // Inside an outlined body the RET is a real subroutine exit that delivers
        // T to the RCALL site, so it is left alone.
        if (_currentFunction?.Name == "main" && !_inOutlinedBody)
        {
            Emit("JMP", "__pymcu_halt");
            _needsHalt = true;
        }
        else
        {
            Emit("RET");
        }
    }

    // SignalSuccess — el callee retorna en el happy path.
    // Emite CLT: pone el T flag a 0.
    // Se inyecta ANTES de cada RET en funciones CanFail (ver CompileReturn).
    private void CompileSignalSuccess()
    {
        Emit("CLT");   // BCLR 6 — T = 0
    }

    // BranchOnError — tras llamar a una función CanFail, ramifica si T == 1.
    // BRTS tiene un rango de ±63 bytes de PC; para targets lejanos usamos la
    // inversión BRTC/RJMP (mismo patrón que EmitBranch para los otros flags).
    private void CompileBranchOnError(BranchOnError boe)
    {
        // BRTS target  →  si T está set, salta a target.
        // EmitBranch("BRTS", target) emitiría BRTC skip; RJMP target; label skip:
        // lo que es correcto para targets fuera del rango del branch corto.
        EmitBranch("BRTS", boe.ErrorLabel);
    }
}

public record LineMapEntry(string File, int Line, uint WordAddr);

[JsonSerializable(typeof(List<LineMapEntry>))]
internal partial class AvrLineMapJsonContext : JsonSerializerContext { }

// ── Var map (--emit-varmap) ───────────────────────────────────────────────────────────────────

// StackVars/StackVarLines hold variables that are stack-spilled (not in registers).
// The int value is the absolute AVR data-space address (RAMSTART + stack offset).
// Params lists parameter names so the debugger can distinguish them from first-line locals.
public record VarMapEntry(
    string Function,
    string File,
    int StartLine,
    Dictionary<string, string> Vars,
    Dictionary<string, int> VarLines,
    Dictionary<string, int>? StackVars = null,
    Dictionary<string, int>? StackVarLines = null,
    List<string>? Params = null);

[JsonSerializable(typeof(List<VarMapEntry>))]
internal partial class AvrVarMapJsonContext : JsonSerializerContext { }