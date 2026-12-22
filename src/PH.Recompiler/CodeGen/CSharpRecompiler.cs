using System.Text;
using PH.Recompiler.Analysis;
using PH.Runtime.Isa;

namespace PH.Recompiler.CodeGen;

/// <summary>
/// Emits statically recompiled C# source files (PH.Generated project) from analyzed ARMv5TE/Thumb functions.
/// Functions run natively with C# local control flow (goto for intra-function branches, inline ALU/Mem ops)
/// and yield cleanly on calls, indirect branches, and backward-edge budgets for IRQ & Nitro SDK thread safety.
/// </summary>
public sealed class CSharpRecompiler
{
    public void EmitProject(AnalysisResult arm9Analysis, string outputDirectory, AnalysisResult? overlay0Analysis = null, int functionsPerFile = 250)
    {
        Directory.CreateDirectory(outputDirectory);
        foreach (string old in Directory.EnumerateFiles(outputDirectory, "*.g.cs"))
        {
            File.Delete(old);
        }

        // Write PH.Generated.csproj
        string csprojPath = Path.Combine(outputDirectory, "PH.Generated.csproj");
        File.WriteAllText(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <RootNamespace>PH.Generated</RootNamespace>
                <AssemblyName>PH.Generated</AssemblyName>
                <NoWarn>CS0162;CS0164;CS0219</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\PH.Runtime\PH.Runtime.csproj" />
              </ItemGroup>
            </Project>
            """);

        var funcs = arm9Analysis.Functions.Values.ToList();
        if (overlay0Analysis is not null)
        {
            var seenKeys = funcs.Select(f => f.EntryAddress | (f.IsThumb ? 1u : 0u)).ToHashSet();
            foreach (var fn in overlay0Analysis.Functions.Values)
            {
                if (seenKeys.Add(fn.EntryAddress | (fn.IsThumb ? 1u : 0u)))
                {
                    funcs.Add(fn);
                }
            }
        }
        int chunkCount = (funcs.Count + functionsPerFile - 1) / functionsPerFile;

        var regBuilder = new StringBuilder();
        regBuilder.AppendLine("using PH.Runtime.Cpu;");
        regBuilder.AppendLine();
        regBuilder.AppendLine("namespace PH.Generated;");
        regBuilder.AppendLine();
        regBuilder.AppendLine("public static class GeneratedFunctionTable");
        regBuilder.AppendLine("{");
        regBuilder.AppendLine("    public static void RegisterAll(Arm9Cpu cpu)");
        regBuilder.AppendLine("    {");

        for (int chunk = 0; chunk < chunkCount; chunk++)
        {
            int start = chunk * functionsPerFile;
            int end = Math.Min(start + functionsPerFile, funcs.Count);
            string className = $"Arm9Chunk_{chunk:D3}";
            var sb = new StringBuilder(64 * 1024);

            sb.AppendLine("using System.Runtime.CompilerServices;");
            sb.AppendLine("using PH.Runtime.Cpu;");
            sb.AppendLine("using PH.Runtime.Hardware;");
            sb.AppendLine("using PH.Runtime.Isa;");
            sb.AppendLine();
            sb.AppendLine("namespace PH.Generated;");
            sb.AppendLine();
            sb.AppendLine($"public static class {className}");
            sb.AppendLine("{");

            for (int i = start; i < end; i++)
            {
                var fn = funcs[i];
                EmitFunction(sb, fn);
                uint key = fn.EntryAddress | (fn.IsThumb ? 1u : 0u);
                regBuilder.AppendLine($"        cpu.RecompiledFunctions[0x{key:X8}u] = {className}.{fn.Name};");
            }

            sb.AppendLine("}");
            File.WriteAllText(Path.Combine(outputDirectory, $"{className}.g.cs"), sb.ToString());
        }

        regBuilder.AppendLine("    }");
        regBuilder.AppendLine("}");
        File.WriteAllText(Path.Combine(outputDirectory, "GeneratedFunctionTable.g.cs"), regBuilder.ToString());
    }

    private static void EmitFunction(StringBuilder sb, DiscoveredFunction fn)
    {
        sb.AppendLine($"    // {(fn.IsThumb ? "Thumb" : "ARM")} @ 0x{fn.EntryAddress:X8} ({fn.Instructions.Count} insts, {fn.SegmentName})");
        sb.AppendLine($"    public static void {fn.Name}(Arm9Cpu cpu)");
        sb.AppendLine("    {");
        sb.AppendLine("        var r = cpu.R;");
        sb.AppendLine("        var bus = cpu.Bus;");
        sb.AppendLine("        int budget = 512;");

        var ordered = fn.Instructions.Values.ToList();
        var validAddrs = fn.Instructions.Keys.ToHashSet();

        // Critical: if CFG discovery included instructions at addresses lower than EntryAddress
        // (e.g., backward branch target before entry), jump directly to EntryAddress on function entry!
        if (ordered.Count > 0 && ordered[0].Address != fn.EntryAddress)
        {
            fn.InternalLabels.Add(fn.EntryAddress);
            sb.AppendLine($"        goto L_{fn.EntryAddress:X8};");
        }

        for (int i = 0; i < ordered.Count; i++)
        {
            var inst = ordered[i];
            uint nextPc = inst.Address + inst.Size;

            if (fn.InternalLabels.Contains(inst.Address))
            {
                sb.AppendLine($"    L_{inst.Address:X8}:");
            }

            EmitInstruction(sb, inst, nextPc, validAddrs, fn.InternalLabels);

            // If next instruction in dictionary is not contiguous and current instruction didn't unconditionally exit,
            // fall out to dispatcher so we never fall through into unrelated bytes.
            if (i + 1 < ordered.Count && ordered[i + 1].Address != nextPc)
            {
                if (!IsUnconditionalTerminator(inst))
                {
                    sb.AppendLine($"        cpu.Pc = 0x{nextPc:X8}u; return;");
                }
            }
            else if (i + 1 == ordered.Count && !IsUnconditionalTerminator(inst))
            {
                sb.AppendLine($"        cpu.Pc = 0x{nextPc:X8}u; return;");
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static bool IsUnconditionalTerminator(in DecodedInstruction inst)
    {
        if (!inst.IsUnconditional) return false;
        return inst.Opcode is ArmOpcode.B or ArmOpcode.Bl or ArmOpcode.BlxImm or ArmOpcode.Bx or ArmOpcode.BlxReg
            || inst.WritesPc;
    }

    private static void EmitInstruction(
        StringBuilder sb,
        in DecodedInstruction inst,
        uint nextPc,
        HashSet<uint> validAddrs,
        HashSet<uint> internalLabels)
    {
        string indent = "        ";
        bool hasCond = !inst.IsUnconditional;

        // Direct internal/external Branch (B)
        if (inst.Opcode == ArmOpcode.B && inst.DirectBranchTarget is uint bTarget)
        {
            bool isInternal = validAddrs.Contains(bTarget) && internalLabels.Contains(bTarget);
            bool isBackward = bTarget <= inst.Address;
            string condExpr = hasCond ? $"cpu.CheckCondition(ArmCondition.{inst.Condition})" : "true";

            sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 2;");
            if (isInternal)
            {
                if (hasCond)
                {
                    sb.AppendLine($"{indent}if ({condExpr}) {{ if (--budget <= 0) {{ cpu.Pc = 0x{bTarget:X8}u; return; }} goto L_{bTarget:X8}; }}");
                }
                else if (isBackward)
                {
                    sb.AppendLine($"{indent}if (--budget <= 0) {{ cpu.Pc = 0x{bTarget:X8}u; return; }}");
                    sb.AppendLine($"{indent}goto L_{bTarget:X8};");
                }
                else
                {
                    sb.AppendLine($"{indent}goto L_{bTarget:X8};");
                }
            }
            else
            {
                if (hasCond)
                {
                    sb.AppendLine($"{indent}if ({condExpr}) {{ cpu.Pc = 0x{bTarget:X8}u; return; }}");
                }
                else
                {
                    sb.AppendLine($"{indent}cpu.Pc = 0x{bTarget:X8}u; return;");
                }
            }
            return;
        }

        // Direct Call (BL / BLX imm)
        if (inst.Opcode is ArmOpcode.Bl or ArmOpcode.BlxImm && inst.DirectBranchTarget is uint callTarget)
        {
            uint lrVal = inst.IsThumb ? (nextPc | 1u) : nextPc;
            string thumbSwitch = inst.Opcode == ArmOpcode.BlxImm
                ? $"cpu.IsThumb = {(inst.TargetIsThumb ? "true" : "false")}; "
                : "";
            sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 3;");
            if (hasCond)
            {
                sb.AppendLine($"{indent}if (cpu.CheckCondition(ArmCondition.{inst.Condition})) {{ r[14] = 0x{lrVal:X8}u; {thumbSwitch}cpu.Pc = 0x{callTarget:X8}u; return; }}");
            }
            else
            {
                sb.AppendLine($"{indent}r[14] = 0x{lrVal:X8}u; {thumbSwitch}cpu.Pc = 0x{callTarget:X8}u; return;");
            }
            return;
        }

        // BX / BLX Rm
        if (inst.Opcode is ArmOpcode.Bx or ArmOpcode.BlxReg)
        {
            uint lrVal = inst.IsThumb ? (nextPc | 1u) : nextPc;
            uint pcRead = inst.Address + (inst.IsThumb ? 4u : 8u);
            string targetExpr = inst.Rm == 15 ? $"0x{pcRead:X8}u" : $"r[{inst.Rm}]";
            string setLr = inst.Opcode == ArmOpcode.BlxReg ? $"r[14] = 0x{lrVal:X8}u; " : "";

            sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 3;");
            if (hasCond)
            {
                sb.AppendLine($"{indent}if (cpu.CheckCondition(ArmCondition.{inst.Condition})) {{ uint _t = {targetExpr}; {setLr}cpu.BranchExchange(_t); return; }}");
            }
            else
            {
                sb.AppendLine($"{indent}{{ uint _t = {targetExpr}; {setLr}cpu.BranchExchange(_t); return; }}");
            }
            return;
        }

        // Fast inline C# lifting for common non-PC-writing ALU / Load / Store instructions!
        if (TryEmitFastInline(sb, inst, nextPc, indent))
        {
            return;
        }

        // Exact fallback for complex ARMv5TE ops (LDM/STM, MSR/MRS, CP15, DSP, PC-writing ALU, SWI)
        if (inst.IsThumb)
        {
            ushort hw = (ushort)(inst.RawWord & 0xFFFF);
            ushort nextHw = (ushort)(inst.RawWord >> 16);
            sb.AppendLine($"{indent}cpu.ExecThumb(0x{inst.Address:X8}u, 0x{hw:X4}, 0x{nextHw:X4});");
        }
        else
        {
            sb.AppendLine($"{indent}cpu.ExecArm(0x{inst.Address:X8}u, 0x{inst.RawWord:X8}u);");
        }

        if (inst.WritesPc || inst.Opcode is ArmOpcode.Swi or ArmOpcode.Mcr)
        {
            if (inst.IsUnconditional && inst.WritesPc)
            {
                sb.AppendLine($"{indent}return;");
            }
            else
            {
                sb.AppendLine($"{indent}if (cpu.Pc != 0x{nextPc:X8}u || cpu.Halted) return;");
            }
        }
    }

    private static bool TryEmitFastInline(StringBuilder sb, in DecodedInstruction inst, uint nextPc, string indent)
    {
        if (inst.WritesPc || inst.ShiftByRegister)
        {
            return false;
        }

        uint pcRead = inst.Address + (inst.IsThumb ? 4u : 8u);
        string condPrefix = inst.IsUnconditional ? "" : $"if (cpu.CheckCondition(ArmCondition.{inst.Condition})) ";

        // Simple immediate or unshifted-register ALU without flag updates (or simple CMP/ADD/SUB/MOV)
        bool simpleOp2 = inst.IsImmediate || (inst.ShiftAmount == 0 && inst.ShiftType == ShiftType.Lsl);
        if (simpleOp2 && inst.Rn != 15 && inst.Rm != 15)
        {
            string op2 = inst.IsImmediate ? $"0x{inst.Immediate:X8}u" : $"r[{inst.Rm}]";

            if (!inst.SetFlags)
            {
                string? stmt = inst.Opcode switch
                {
                    ArmOpcode.Mov => $"r[{inst.Rd}] = {op2};",
                    ArmOpcode.Mvn => $"r[{inst.Rd}] = ~{op2};",
                    ArmOpcode.Add => $"r[{inst.Rd}] = r[{inst.Rn}] + {op2};",
                    ArmOpcode.Sub => $"r[{inst.Rd}] = r[{inst.Rn}] - {op2};",
                    ArmOpcode.And => $"r[{inst.Rd}] = r[{inst.Rn}] & {op2};",
                    ArmOpcode.Orr => $"r[{inst.Rd}] = r[{inst.Rn}] | {op2};",
                    ArmOpcode.Eor => $"r[{inst.Rd}] = r[{inst.Rn}] ^ {op2};",
                    ArmOpcode.Bic => $"r[{inst.Rd}] = r[{inst.Rn}] & ~{op2};",
                    _ => null
                };
                if (stmt is not null)
                {
                    sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 2; {condPrefix}{stmt}");
                    return true;
                }
            }
            else if (inst.Opcode == ArmOpcode.Cmp)
            {
                sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 2; {condPrefix}cpu.SetCmp(r[{inst.Rn}], {op2});");
                return true;
            }
            else if (inst.Opcode == ArmOpcode.Add)
            {
                sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 2; {condPrefix}r[{inst.Rd}] = cpu.AddS(r[{inst.Rn}], {op2});");
                return true;
            }
            else if (inst.Opcode == ArmOpcode.Sub)
            {
                sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 2; {condPrefix}r[{inst.Rd}] = cpu.SubS(r[{inst.Rn}], {op2});");
                return true;
            }
        }

        // Fast immediate pre-indexed non-writeback LDR / STR / LDRH / STRH / LDRB / STRB
        if (inst.IsImmediate && inst.PreIndex && !inst.WriteBack && inst.Rd != 15)
        {
            string baseExpr = inst.Rn == 15
                ? $"0x{(inst.IsThumb ? (pcRead & ~3u) : pcRead):X8}u"
                : $"r[{inst.Rn}]";
            string ea = inst.Immediate == 0
                ? baseExpr
                : (inst.AddOffset ? $"({baseExpr} + 0x{inst.Immediate:X}u)" : $"({baseExpr} - 0x{inst.Immediate:X}u)");

            string? lsStmt = inst.Opcode switch
            {
                ArmOpcode.Ldr => $"r[{inst.Rd}] = cpu.Load32Rot({ea});",
                ArmOpcode.Str => $"bus.Write32({ea}, r[{inst.Rd}]);",
                ArmOpcode.Ldrh => $"r[{inst.Rd}] = bus.Read16({ea});",
                ArmOpcode.Strh => $"bus.Write16({ea}, (ushort)r[{inst.Rd}]);",
                ArmOpcode.Ldrb => $"r[{inst.Rd}] = bus.Read8({ea});",
                ArmOpcode.Strb => $"bus.Write8({ea}, (byte)r[{inst.Rd}]);",
                ArmOpcode.Ldrsb => $"r[{inst.Rd}] = (uint)(sbyte)bus.Read8({ea});",
                ArmOpcode.Ldrsh => $"r[{inst.Rd}] = (uint)(short)bus.Read16({ea});",
                _ => null
            };
            if (lsStmt is not null)
            {
                sb.AppendLine($"{indent}cpu.InstructionsExecuted++; cpu.Cycles += 3; {condPrefix}{lsStmt}");
                return true;
            }
        }

        return false;
    }
}
