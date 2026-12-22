using System.Numerics;

namespace PH.Runtime.Isa;

/// <summary>
/// Full ARMv5TE (ARM946E-S) 32-bit ARM instruction decoder.
/// </summary>
public static class ArmDecoder
{
    public static DecodedInstruction Decode(uint address, uint word)
    {
        var cond = (ArmCondition)(word >> 28);

        // Unconditional ARMv5 extensions (cond == 0xF)
        if (cond == ArmCondition.NV)
        {
            return DecodeUnconditional(address, word);
        }

        uint bits27_25 = (word >> 25) & 0x7;

        switch (bits27_25)
        {
            case 0b000:
                return DecodeGroup000(address, word, cond);
            case 0b001:
                return DecodeGroup001(address, word, cond);
            case 0b010:
                return DecodeLoadStoreImm(address, word, cond);
            case 0b011:
                if ((word & (1u << 4)) == 0)
                {
                    return DecodeLoadStoreReg(address, word, cond);
                }
                return Unknown(address, word, cond);
            case 0b100:
                return DecodeLdmStm(address, word, cond);
            case 0b101:
                return DecodeBranch(address, word, cond);
            case 0b110:
                return DecodeCoprocessorLoadStore(address, word, cond);
            case 0b111:
                return DecodeGroup111(address, word, cond);
            default:
                return Unknown(address, word, cond);
        }
    }

    private static DecodedInstruction DecodeUnconditional(uint address, uint word)
    {
        // BLX <label>: 1111 101H offset24
        if (((word >> 25) & 0x7) == 0b101)
        {
            int imm24 = SignExtend24(word & 0x00FFFFFF);
            int h = (int)((word >> 24) & 1);
            int offset = (imm24 << 2) | (h << 1);
            return new DecodedInstruction
            {
                Address = address,
                RawWord = word,
                Size = 4,
                IsThumb = false,
                Condition = ArmCondition.NV,
                Opcode = ArmOpcode.BlxImm,
                SignedOffset = offset
            };
        }

        // PLD: 1111 01I1 U101 Rn 1111 offset12
        if ((word & 0xFD70F000) == 0xF550F000)
        {
            return new DecodedInstruction
            {
                Address = address,
                RawWord = word,
                Size = 4,
                IsThumb = false,
                Condition = ArmCondition.NV,
                Opcode = ArmOpcode.Pld,
                Rn = (byte)((word >> 16) & 0xF)
            };
        }

        return Unknown(address, word, ArmCondition.NV);
    }

    private static DecodedInstruction DecodeGroup000(uint address, uint word, ArmCondition cond)
    {
        uint bit4 = (word >> 4) & 1;
        uint bit7 = (word >> 7) & 1;
        uint op24_21 = (word >> 21) & 0xF;
        bool sBit = ((word >> 20) & 1) != 0;

        // Multiplies & SWP: bit7=1, bit4=1, bits[6:5]=00
        if (bit7 == 1 && bit4 == 1)
        {
            uint bits6_5 = (word >> 5) & 0x3;
            if (bits6_5 == 0)
            {
                // MUL / MLA
                if (((word >> 22) & 0x3F) == 0)
                {
                    bool accumulate = ((word >> 21) & 1) != 0;
                    return new DecodedInstruction
                    {
                        Address = address,
                        RawWord = word,
                        Size = 4,
                        Condition = cond,
                        Opcode = accumulate ? ArmOpcode.Mla : ArmOpcode.Mul,
                        SetFlags = sBit,
                        Rd = (byte)((word >> 16) & 0xF),
                        Rn = (byte)((word >> 12) & 0xF),
                        Rs = (byte)((word >> 8) & 0xF),
                        Rm = (byte)(word & 0xF)
                    };
                }

                // UMULL / UMLAL / SMULL / SMLAL
                if (((word >> 23) & 0x1F) == 0b00001)
                {
                    var opcode = ((word >> 21) & 0x3) switch
                    {
                        0 => ArmOpcode.Umull,
                        1 => ArmOpcode.Umlal,
                        2 => ArmOpcode.Smull,
                        _ => ArmOpcode.Smlal
                    };
                    return new DecodedInstruction
                    {
                        Address = address,
                        RawWord = word,
                        Size = 4,
                        Condition = cond,
                        Opcode = opcode,
                        SetFlags = sBit,
                        Rd = (byte)((word >> 16) & 0xF), // RdHi
                        Rn = (byte)((word >> 12) & 0xF), // RdLo
                        Rs = (byte)((word >> 8) & 0xF),
                        Rm = (byte)(word & 0xF)
                    };
                }

                // SWP / SWPB
                if (((word >> 23) & 0x1F) == 0b00010 && ((word >> 20) & 0x3) == 0 && ((word >> 8) & 0xF) == 0)
                {
                    bool isByte = ((word >> 22) & 1) != 0;
                    return new DecodedInstruction
                    {
                        Address = address,
                        RawWord = word,
                        Size = 4,
                        Condition = cond,
                        Opcode = isByte ? ArmOpcode.Swpb : ArmOpcode.Swp,
                        Rn = (byte)((word >> 16) & 0xF),
                        Rd = (byte)((word >> 12) & 0xF),
                        Rm = (byte)(word & 0xF)
                    };
                }

                return Unknown(address, word, cond);
            }

            // Extra Load/Store (LDRH, STRH, LDRSB, LDRSH, LDRD, STRD)
            return DecodeExtraLoadStore(address, word, cond);
        }

        // Misc ARMv5 instructions: bits[24:23] == 10 && S == 0
        if ((op24_21 & 0xC) == 0x8 && !sBit)
        {
            uint bits7_4 = (word >> 4) & 0xF;

            // BX Rm
            if ((word & 0x0FFFFFF0) == 0x012FFF10)
            {
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = ArmOpcode.Bx,
                    Rm = (byte)(word & 0xF)
                };
            }

            // BLX Rm
            if ((word & 0x0FFFFFF0) == 0x012FFF30)
            {
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = ArmOpcode.BlxReg,
                    Rm = (byte)(word & 0xF)
                };
            }

            // CLZ Rd, Rm
            if ((word & 0x0FFF0FF0) == 0x016F0F10)
            {
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = ArmOpcode.Clz,
                    Rd = (byte)((word >> 12) & 0xF),
                    Rm = (byte)(word & 0xF)
                };
            }

            // BKPT
            if ((word & 0x0FF000F0) == 0x01200070)
            {
                uint imm = (((word >> 8) & 0xFFF) << 4) | (word & 0xF);
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = ArmOpcode.Bkpt,
                    Immediate = imm
                };
            }

            // MRS
            if ((word & 0x0FBF0FFF) == 0x010F0000)
            {
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = ArmOpcode.Mrs,
                    SBit = ((word >> 22) & 1) != 0,
                    Rd = (byte)((word >> 12) & 0xF)
                };
            }

            // MSR (register)
            if ((word & 0x0FB0FFF0) == 0x0120F000)
            {
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = ArmOpcode.MsrReg,
                    SBit = ((word >> 22) & 1) != 0,
                    FieldMask = (byte)((word >> 16) & 0xF),
                    Rm = (byte)(word & 0xF)
                };
            }

            // Saturating DSP: QADD, QSUB, QDADD, QDSUB (bits[7:4] == 0101)
            if (bits7_4 == 0b0101)
            {
                var qOp = ((word >> 21) & 0x3) switch
                {
                    0 => ArmOpcode.Qadd,
                    1 => ArmOpcode.Qsub,
                    2 => ArmOpcode.Qdadd,
                    _ => ArmOpcode.Qdsub
                };
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = qOp,
                    Rn = (byte)((word >> 16) & 0xF),
                    Rd = (byte)((word >> 12) & 0xF),
                    Rm = (byte)(word & 0xF)
                };
            }

            // Signed DSP Multiplies (bit7=1, bit4=0): SMLAxy, SMLAWy/SMULWy, SMLALxy, SMULxy
            if (bit7 == 1 && bit4 == 0)
            {
                byte xy = (byte)((word >> 5) & 0x3); // bit0=x (Rm half), bit1=y (Rs half)
                uint subOp = (word >> 21) & 0x3;
                ArmOpcode dspOp = subOp switch
                {
                    0 => ArmOpcode.SmlaXy,
                    1 => (xy & 1) == 0 ? ArmOpcode.SmlawY : ArmOpcode.SmulwY,
                    2 => ArmOpcode.SmlalXy,
                    _ => ArmOpcode.SmulXy
                };

                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = dspOp,
                    Rd = (byte)((word >> 16) & 0xF),
                    Rn = (byte)((word >> 12) & 0xF),
                    Rs = (byte)((word >> 8) & 0xF),
                    Rm = (byte)(word & 0xF),
                    FieldMask = xy
                };
            }
        }

        // Standard Data Processing (register / register-shifted-register)
        bool shiftByReg = bit4 == 1;
        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = MapAluOpcode(op24_21),
            SetFlags = sBit,
            IsImmediate = false,
            Rn = (byte)((word >> 16) & 0xF),
            Rd = (byte)((word >> 12) & 0xF),
            Rm = (byte)(word & 0xF),
            ShiftType = (ShiftType)((word >> 5) & 0x3),
            ShiftByRegister = shiftByReg,
            Rs = shiftByReg ? (byte)((word >> 8) & 0xF) : (byte)0,
            ShiftAmount = shiftByReg ? (byte)0 : (byte)((word >> 7) & 0x1F)
        };
    }

    private static DecodedInstruction DecodeGroup001(uint address, uint word, ArmCondition cond)
    {
        uint op24_21 = (word >> 21) & 0xF;
        bool sBit = ((word >> 20) & 1) != 0;

        uint imm8 = word & 0xFF;
        int rot = (int)(((word >> 8) & 0xF) * 2);
        uint rotatedImm = BitOperations.RotateRight(imm8, rot);

        // MSR immediate: bits[24:23] == 10, bit21 == 1, S == 0
        if ((op24_21 & 0xC) == 0x8 && !sBit)
        {
            if ((op24_21 & 1) == 1)
            {
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = word,
                    Size = 4,
                    Condition = cond,
                    Opcode = ArmOpcode.MsrImm,
                    SBit = ((word >> 22) & 1) != 0,
                    FieldMask = (byte)((word >> 16) & 0xF),
                    IsImmediate = true,
                    Immediate = rotatedImm,
                    ShiftAmount = (byte)rot
                };
            }
            return Unknown(address, word, cond);
        }

        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = MapAluOpcode(op24_21),
            SetFlags = sBit,
            IsImmediate = true,
            Rn = (byte)((word >> 16) & 0xF),
            Rd = (byte)((word >> 12) & 0xF),
            Immediate = rotatedImm,
            ShiftAmount = (byte)rot // preserve rot so shifter_carry_out is exact when rot != 0
        };
    }

    private static DecodedInstruction DecodeExtraLoadStore(uint address, uint word, ArmCondition cond)
    {
        bool p = ((word >> 24) & 1) != 0;
        bool u = ((word >> 23) & 1) != 0;
        bool imm = ((word >> 22) & 1) != 0;
        bool w = ((word >> 21) & 1) != 0;
        bool l = ((word >> 20) & 1) != 0;
        uint sh = (word >> 5) & 0x3;

        ArmOpcode opcode = (l, sh) switch
        {
            (false, 1) => ArmOpcode.Strh,
            (false, 2) => ArmOpcode.Ldrd,
            (false, 3) => ArmOpcode.Strd,
            (true, 1) => ArmOpcode.Ldrh,
            (true, 2) => ArmOpcode.Ldrsb,
            (true, 3) => ArmOpcode.Ldrsh,
            _ => ArmOpcode.Unknown
        };

        uint imm8 = (((word >> 8) & 0xF) << 4) | (word & 0xF);

        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = opcode,
            PreIndex = p,
            AddOffset = u,
            IsImmediate = imm,
            WriteBack = w || !p,
            Rn = (byte)((word >> 16) & 0xF),
            Rd = (byte)((word >> 12) & 0xF),
            Rm = imm ? (byte)0 : (byte)(word & 0xF),
            Immediate = imm ? imm8 : 0
        };
    }

    private static DecodedInstruction DecodeLoadStoreImm(uint address, uint word, ArmCondition cond)
    {
        bool p = ((word >> 24) & 1) != 0;
        bool u = ((word >> 23) & 1) != 0;
        bool b = ((word >> 22) & 1) != 0;
        bool w = ((word >> 21) & 1) != 0;
        bool l = ((word >> 20) & 1) != 0;

        ArmOpcode opcode = (l, b) switch
        {
            (true, false) => ArmOpcode.Ldr,
            (true, true) => ArmOpcode.Ldrb,
            (false, false) => ArmOpcode.Str,
            (false, true) => ArmOpcode.Strb
        };

        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = opcode,
            PreIndex = p,
            AddOffset = u,
            WriteBack = w || !p,
            IsImmediate = true,
            Rn = (byte)((word >> 16) & 0xF),
            Rd = (byte)((word >> 12) & 0xF),
            Immediate = word & 0xFFF
        };
    }

    private static DecodedInstruction DecodeLoadStoreReg(uint address, uint word, ArmCondition cond)
    {
        bool p = ((word >> 24) & 1) != 0;
        bool u = ((word >> 23) & 1) != 0;
        bool b = ((word >> 22) & 1) != 0;
        bool w = ((word >> 21) & 1) != 0;
        bool l = ((word >> 20) & 1) != 0;

        ArmOpcode opcode = (l, b) switch
        {
            (true, false) => ArmOpcode.Ldr,
            (true, true) => ArmOpcode.Ldrb,
            (false, false) => ArmOpcode.Str,
            (false, true) => ArmOpcode.Strb
        };

        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = opcode,
            PreIndex = p,
            AddOffset = u,
            WriteBack = w || !p,
            IsImmediate = false,
            Rn = (byte)((word >> 16) & 0xF),
            Rd = (byte)((word >> 12) & 0xF),
            Rm = (byte)(word & 0xF),
            ShiftType = (ShiftType)((word >> 5) & 0x3),
            ShiftAmount = (byte)((word >> 7) & 0x1F)
        };
    }

    private static DecodedInstruction DecodeLdmStm(uint address, uint word, ArmCondition cond)
    {
        bool p = ((word >> 24) & 1) != 0;
        bool u = ((word >> 23) & 1) != 0;
        bool s = ((word >> 22) & 1) != 0;
        bool w = ((word >> 21) & 1) != 0;
        bool l = ((word >> 20) & 1) != 0;

        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = l ? ArmOpcode.Ldm : ArmOpcode.Stm,
            PreIndex = p,
            AddOffset = u,
            SBit = s,
            WriteBack = w,
            Rn = (byte)((word >> 16) & 0xF),
            RegisterList = (ushort)(word & 0xFFFF)
        };
    }

    private static DecodedInstruction DecodeBranch(uint address, uint word, ArmCondition cond)
    {
        bool link = ((word >> 24) & 1) != 0;
        int offset = SignExtend24(word & 0x00FFFFFF) << 2;

        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = link ? ArmOpcode.Bl : ArmOpcode.B,
            SignedOffset = offset
        };
    }

    private static DecodedInstruction DecodeCoprocessorLoadStore(uint address, uint word, ArmCondition cond)
    {
        bool l = ((word >> 20) & 1) != 0;
        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = l ? ArmOpcode.Ldc : ArmOpcode.Stc,
            Coprocessor = (byte)((word >> 8) & 0xF),
            Rn = (byte)((word >> 16) & 0xF),
            Rd = (byte)((word >> 12) & 0xF),
            Immediate = (word & 0xFF) << 2
        };
    }

    private static DecodedInstruction DecodeGroup111(uint address, uint word, ArmCondition cond)
    {
        // SWI: bits[27:24] == 1111
        if (((word >> 24) & 0xF) == 0xF)
        {
            return new DecodedInstruction
            {
                Address = address,
                RawWord = word,
                Size = 4,
                Condition = cond,
                Opcode = ArmOpcode.Swi,
                IsImmediate = true,
                Immediate = word & 0x00FFFFFF
            };
        }

        // Coprocessor: MCR / MRC / CDP
        bool isRegTransfer = ((word >> 4) & 1) != 0;
        if (isRegTransfer)
        {
            bool isMrc = ((word >> 20) & 1) != 0;
            return new DecodedInstruction
            {
                Address = address,
                RawWord = word,
                Size = 4,
                Condition = cond,
                Opcode = isMrc ? ArmOpcode.Mrc : ArmOpcode.Mcr,
                Coprocessor = (byte)((word >> 8) & 0xF),
                CpOpc1 = (byte)((word >> 21) & 0x7),
                CpOpc2 = (byte)((word >> 5) & 0x7),
                Rn = (byte)((word >> 16) & 0xF),
                Rd = (byte)((word >> 12) & 0xF),
                Rm = (byte)(word & 0xF)
            };
        }

        return new DecodedInstruction
        {
            Address = address,
            RawWord = word,
            Size = 4,
            Condition = cond,
            Opcode = ArmOpcode.Cdp,
            Coprocessor = (byte)((word >> 8) & 0xF)
        };
    }

    private static ArmOpcode MapAluOpcode(uint op) => op switch
    {
        0x0 => ArmOpcode.And,
        0x1 => ArmOpcode.Eor,
        0x2 => ArmOpcode.Sub,
        0x3 => ArmOpcode.Rsb,
        0x4 => ArmOpcode.Add,
        0x5 => ArmOpcode.Adc,
        0x6 => ArmOpcode.Sbc,
        0x7 => ArmOpcode.Rsc,
        0x8 => ArmOpcode.Tst,
        0x9 => ArmOpcode.Teq,
        0xA => ArmOpcode.Cmp,
        0xB => ArmOpcode.Cmn,
        0xC => ArmOpcode.Orr,
        0xD => ArmOpcode.Mov,
        0xE => ArmOpcode.Bic,
        _ => ArmOpcode.Mvn
    };

    private static int SignExtend24(uint val) => ((int)(val << 8)) >> 8;

    private static DecodedInstruction Unknown(uint address, uint word, ArmCondition cond) => new()
    {
        Address = address,
        RawWord = word,
        Size = 4,
        IsThumb = false,
        Condition = cond,
        Opcode = ArmOpcode.Unknown
    };
}
