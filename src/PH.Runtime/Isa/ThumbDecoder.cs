namespace PH.Runtime.Isa;

/// <summary>
/// Full ARMv5TE (ARM946E-S) 16-bit Thumb instruction decoder (including 32-bit BL / BLX pairs).
/// </summary>
public static class ThumbDecoder
{
    public static DecodedInstruction Decode(uint address, ushort hw, ushort nextHw = 0)
    {
        uint top3 = (uint)(hw >> 13);

        switch (top3)
        {
            case 0b000:
                return DecodeShiftOrAddSub(address, hw);
            case 0b001:
                return DecodeMovCmpAddSubImm(address, hw);
            case 0b010:
                return DecodeGroup010(address, hw);
            case 0b011:
                return DecodeLoadStoreWordByteImm(address, hw);
            case 0b100:
                return DecodeHalfwordOrSpLoadStore(address, hw);
            case 0b101:
                return DecodeLoadAddrOrMisc(address, hw);
            case 0b110:
                return DecodeLdmStmOrCondBranch(address, hw);
            case 0b111:
                return DecodeBranches(address, hw, nextHw);
            default:
                return Unknown(address, hw);
        }
    }

    private static DecodedInstruction DecodeShiftOrAddSub(uint address, ushort hw)
    {
        uint op = (uint)((hw >> 11) & 0x3);
        byte rd = (byte)(hw & 0x7);
        byte rs = (byte)((hw >> 3) & 0x7);

        if (op == 0b11)
        {
            bool isImm = ((hw >> 10) & 1) != 0;
            bool isSub = ((hw >> 9) & 1) != 0;
            byte rnOrImm = (byte)((hw >> 6) & 0x7);

            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = isSub ? ArmOpcode.Sub : ArmOpcode.Add,
                SetFlags = true,
                Rd = rd,
                Rn = rs,
                IsImmediate = isImm,
                Immediate = isImm ? rnOrImm : 0u,
                Rm = isImm ? (byte)0 : rnOrImm
            };
        }

        byte imm5 = (byte)((hw >> 6) & 0x1F);
        return new DecodedInstruction
        {
            Address = address,
            RawWord = hw,
            Size = 2,
            IsThumb = true,
            Condition = ArmCondition.AL,
            Opcode = ArmOpcode.Mov,
            SetFlags = true,
            Rd = rd,
            Rm = rs,
            ShiftType = (ShiftType)op,
            ShiftAmount = imm5
        };
    }

    private static DecodedInstruction DecodeMovCmpAddSubImm(uint address, ushort hw)
    {
        uint op = (uint)((hw >> 11) & 0x3);
        byte reg = (byte)((hw >> 8) & 0x7);
        byte imm8 = (byte)(hw & 0xFF);

        ArmOpcode opcode = op switch
        {
            0 => ArmOpcode.Mov,
            1 => ArmOpcode.Cmp,
            2 => ArmOpcode.Add,
            _ => ArmOpcode.Sub
        };

        return new DecodedInstruction
        {
            Address = address,
            RawWord = hw,
            Size = 2,
            IsThumb = true,
            Condition = ArmCondition.AL,
            Opcode = opcode,
            SetFlags = true,
            Rd = reg,
            Rn = reg,
            IsImmediate = true,
            Immediate = imm8
        };
    }

    private static DecodedInstruction DecodeGroup010(uint address, ushort hw)
    {
        // ALU register operations: 010000
        if ((hw >> 10) == 0b010000)
        {
            uint op = (uint)((hw >> 6) & 0xF);
            byte rd = (byte)(hw & 0x7);
            byte rm = (byte)((hw >> 3) & 0x7);

            return op switch
            {
                0x0 => ThumbAlu(address, hw, ArmOpcode.And, rd, rd, rm),
                0x1 => ThumbAlu(address, hw, ArmOpcode.Eor, rd, rd, rm),
                0x2 => ThumbShiftReg(address, hw, rd, rm, ShiftType.Lsl),
                0x3 => ThumbShiftReg(address, hw, rd, rm, ShiftType.Lsr),
                0x4 => ThumbShiftReg(address, hw, rd, rm, ShiftType.Asr),
                0x5 => ThumbAlu(address, hw, ArmOpcode.Adc, rd, rd, rm),
                0x6 => ThumbAlu(address, hw, ArmOpcode.Sbc, rd, rd, rm),
                0x7 => ThumbShiftReg(address, hw, rd, rm, ShiftType.Ror),
                0x8 => ThumbAlu(address, hw, ArmOpcode.Tst, rd, rd, rm),
                0x9 => new DecodedInstruction
                {
                    Address = address,
                    RawWord = hw,
                    Size = 2,
                    IsThumb = true,
                    Condition = ArmCondition.AL,
                    Opcode = ArmOpcode.Rsb,
                    SetFlags = true,
                    Rd = rd,
                    Rn = rm,
                    IsImmediate = true,
                    Immediate = 0
                },
                0xA => ThumbAlu(address, hw, ArmOpcode.Cmp, rd, rd, rm),
                0xB => ThumbAlu(address, hw, ArmOpcode.Cmn, rd, rd, rm),
                0xC => ThumbAlu(address, hw, ArmOpcode.Orr, rd, rd, rm),
                0xD => new DecodedInstruction
                {
                    Address = address,
                    RawWord = hw,
                    Size = 2,
                    IsThumb = true,
                    Condition = ArmCondition.AL,
                    Opcode = ArmOpcode.Mul,
                    SetFlags = true,
                    Rd = rd,
                    Rm = rm,
                    Rs = rd
                },
                0xE => ThumbAlu(address, hw, ArmOpcode.Bic, rd, rd, rm),
                _ => ThumbAlu(address, hw, ArmOpcode.Mvn, rd, rd, rm)
            };
        }

        // Hi-register ops / BX / BLX Rm: 010001
        if ((hw >> 10) == 0b010001)
        {
            uint op = (uint)((hw >> 8) & 0x3);
            byte h1 = (byte)((hw >> 7) & 1);
            byte h2 = (byte)((hw >> 6) & 1);
            byte rd = (byte)((hw & 0x7) | (h1 << 3));
            byte rm = (byte)(((hw >> 3) & 0x7) | (h2 << 3));

            if (op == 0b11)
            {
                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = hw,
                    Size = 2,
                    IsThumb = true,
                    Condition = ArmCondition.AL,
                    Opcode = h1 != 0 ? ArmOpcode.BlxReg : ArmOpcode.Bx,
                    Rm = rm
                };
            }

            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = op switch
                {
                    0 => ArmOpcode.Add,
                    1 => ArmOpcode.Cmp,
                    _ => ArmOpcode.Mov
                },
                SetFlags = op == 1,
                Rd = rd,
                Rn = rd,
                Rm = rm
            };
        }

        // PC-relative load: 01001 Rd imm8
        if ((hw >> 11) == 0b01001)
        {
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = ArmOpcode.Ldr,
                PreIndex = true,
                AddOffset = true,
                IsImmediate = true,
                Rd = (byte)((hw >> 8) & 0x7),
                Rn = 15,
                Immediate = (uint)((hw & 0xFF) << 2)
            };
        }

        // Load/Store with register offset: 0101 op3 Rm Rn Rd
        uint lsOp = (uint)((hw >> 9) & 0x7);
        ArmOpcode opcode = lsOp switch
        {
            0b000 => ArmOpcode.Str,
            0b001 => ArmOpcode.Strh,
            0b010 => ArmOpcode.Strb,
            0b011 => ArmOpcode.Ldrsb,
            0b100 => ArmOpcode.Ldr,
            0b101 => ArmOpcode.Ldrh,
            0b110 => ArmOpcode.Ldrb,
            _ => ArmOpcode.Ldrsh
        };

        return new DecodedInstruction
        {
            Address = address,
            RawWord = hw,
            Size = 2,
            IsThumb = true,
            Condition = ArmCondition.AL,
            Opcode = opcode,
            PreIndex = true,
            AddOffset = true,
            IsImmediate = false,
            Rd = (byte)(hw & 0x7),
            Rn = (byte)((hw >> 3) & 0x7),
            Rm = (byte)((hw >> 6) & 0x7)
        };
    }

    private static DecodedInstruction DecodeLoadStoreWordByteImm(uint address, ushort hw)
    {
        bool isByte = ((hw >> 12) & 1) != 0;
        bool isLoad = ((hw >> 11) & 1) != 0;
        uint imm5 = (uint)((hw >> 6) & 0x1F);

        ArmOpcode opcode = (isLoad, isByte) switch
        {
            (false, false) => ArmOpcode.Str,
            (true, false) => ArmOpcode.Ldr,
            (false, true) => ArmOpcode.Strb,
            (true, true) => ArmOpcode.Ldrb
        };

        return new DecodedInstruction
        {
            Address = address,
            RawWord = hw,
            Size = 2,
            IsThumb = true,
            Condition = ArmCondition.AL,
            Opcode = opcode,
            PreIndex = true,
            AddOffset = true,
            IsImmediate = true,
            Rd = (byte)(hw & 0x7),
            Rn = (byte)((hw >> 3) & 0x7),
            Immediate = isByte ? imm5 : (imm5 << 2)
        };
    }

    private static DecodedInstruction DecodeHalfwordOrSpLoadStore(uint address, ushort hw)
    {
        bool isSpRel = ((hw >> 12) & 1) != 0;
        bool isLoad = ((hw >> 11) & 1) != 0;

        if (!isSpRel)
        {
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = isLoad ? ArmOpcode.Ldrh : ArmOpcode.Strh,
                PreIndex = true,
                AddOffset = true,
                IsImmediate = true,
                Rd = (byte)(hw & 0x7),
                Rn = (byte)((hw >> 3) & 0x7),
                Immediate = (uint)(((hw >> 6) & 0x1F) << 1)
            };
        }

        return new DecodedInstruction
        {
            Address = address,
            RawWord = hw,
            Size = 2,
            IsThumb = true,
            Condition = ArmCondition.AL,
            Opcode = isLoad ? ArmOpcode.Ldr : ArmOpcode.Str,
            PreIndex = true,
            AddOffset = true,
            IsImmediate = true,
            Rd = (byte)((hw >> 8) & 0x7),
            Rn = 13,
            Immediate = (uint)((hw & 0xFF) << 2)
        };
    }

    private static DecodedInstruction DecodeLoadAddrOrMisc(uint address, ushort hw)
    {
        // Load address (ADD Rd, PC/SP, #imm8*4): 1010
        if ((hw >> 12) == 0b1010)
        {
            bool useSp = ((hw >> 11) & 1) != 0;
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = ArmOpcode.Add,
                SetFlags = false,
                Rd = (byte)((hw >> 8) & 0x7),
                Rn = useSp ? (byte)13 : (byte)15,
                IsImmediate = true,
                Immediate = (uint)((hw & 0xFF) << 2)
            };
        }

        // Misc: 1011
        // ADD/SUB SP, #imm7*4: 1011 0000 S imm7
        if ((hw >> 8) == 0b10110000)
        {
            bool isSub = ((hw >> 7) & 1) != 0;
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = isSub ? ArmOpcode.Sub : ArmOpcode.Add,
                SetFlags = false,
                Rd = 13,
                Rn = 13,
                IsImmediate = true,
                Immediate = (uint)((hw & 0x7F) << 2)
            };
        }

        // PUSH: 1011 010 R reglist8 -> STMDB SP!, {reglist, LR?}
        if ((hw & 0xFE00) == 0xB400)
        {
            ushort list = (ushort)(hw & 0xFF);
            if (((hw >> 8) & 1) != 0)
            {
                list |= 1 << 14; // LR
            }
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = ArmOpcode.Stm,
                PreIndex = true,
                AddOffset = false,
                WriteBack = true,
                Rn = 13,
                RegisterList = list
            };
        }

        // POP: 1011 110 R reglist8 -> LDMIA SP!, {reglist, PC?}
        if ((hw & 0xFE00) == 0xBC00)
        {
            ushort list = (ushort)(hw & 0xFF);
            if (((hw >> 8) & 1) != 0)
            {
                list |= 1 << 15; // PC
            }
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = ArmOpcode.Ldm,
                PreIndex = false,
                AddOffset = true,
                WriteBack = true,
                Rn = 13,
                RegisterList = list
            };
        }

        // BKPT: 1011 1110 imm8
        if ((hw >> 8) == 0b10111110)
        {
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = ArmOpcode.Bkpt,
                IsImmediate = true,
                Immediate = (uint)(hw & 0xFF)
            };
        }

        return Unknown(address, hw);
    }

    private static DecodedInstruction DecodeLdmStmOrCondBranch(uint address, ushort hw)
    {
        // STMIA / LDMIA: 1100 L Rn reglist8
        if ((hw >> 12) == 0b1100)
        {
            bool isLoad = ((hw >> 11) & 1) != 0;
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = isLoad ? ArmOpcode.Ldm : ArmOpcode.Stm,
                PreIndex = false,
                AddOffset = true,
                WriteBack = true,
                Rn = (byte)((hw >> 8) & 0x7),
                RegisterList = (ushort)(hw & 0xFF)
            };
        }

        // Conditional branch or SWI: 1101 cond imm8
        var cond = (ArmCondition)((hw >> 8) & 0xF);
        if (cond == ArmCondition.NV)
        {
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = ArmOpcode.Swi,
                IsImmediate = true,
                Immediate = (uint)(hw & 0xFF)
            };
        }
        if (cond == ArmCondition.AL)
        {
            return Unknown(address, hw);
        }

        int offset = ((sbyte)(hw & 0xFF)) << 1;
        return new DecodedInstruction
        {
            Address = address,
            RawWord = hw,
            Size = 2,
            IsThumb = true,
            Condition = cond,
            Opcode = ArmOpcode.B,
            SignedOffset = offset
        };
    }

    private static DecodedInstruction DecodeBranches(uint address, ushort hw, ushort nextHw)
    {
        uint op = (uint)((hw >> 11) & 0x3);

        // Unconditional branch: 11100 imm11
        if (op == 0b00)
        {
            int imm11 = ((int)((uint)(hw & 0x7FF) << 21)) >> 21;
            return new DecodedInstruction
            {
                Address = address,
                RawWord = hw,
                Size = 2,
                IsThumb = true,
                Condition = ArmCondition.AL,
                Opcode = ArmOpcode.B,
                SignedOffset = imm11 << 1
            };
        }

        // 32-bit BL / BLX pair: first halfword is 11110 imm11
        if (op == 0b10)
        {
            uint nextOp = (uint)(nextHw >> 11);
            if (nextOp is 0b11111 or 0b11101)
            {
                int high = ((int)((uint)(hw & 0x7FF) << 21)) >> 21;
                int low = nextHw & 0x7FF;
                int offset = (high << 12) | (low << 1);
                bool isBlx = nextOp == 0b11101;

                return new DecodedInstruction
                {
                    Address = address,
                    RawWord = (uint)hw | ((uint)nextHw << 16),
                    Size = 4,
                    IsThumb = true,
                    Condition = ArmCondition.AL,
                    Opcode = isBlx ? ArmOpcode.BlxImm : ArmOpcode.Bl,
                    SignedOffset = offset
                };
            }
        }

        return Unknown(address, hw);
    }

    private static DecodedInstruction ThumbAlu(uint address, ushort hw, ArmOpcode op, byte rd, byte rn, byte rm) => new()
    {
        Address = address,
        RawWord = hw,
        Size = 2,
        IsThumb = true,
        Condition = ArmCondition.AL,
        Opcode = op,
        SetFlags = true,
        Rd = rd,
        Rn = rn,
        Rm = rm
    };

    private static DecodedInstruction ThumbShiftReg(uint address, ushort hw, byte rd, byte rs, ShiftType shift) => new()
    {
        Address = address,
        RawWord = hw,
        Size = 2,
        IsThumb = true,
        Condition = ArmCondition.AL,
        Opcode = ArmOpcode.Mov,
        SetFlags = true,
        Rd = rd,
        Rm = rd,
        Rs = rs,
        ShiftType = shift,
        ShiftByRegister = true
    };

    private static DecodedInstruction Unknown(uint address, ushort hw) => new()
    {
        Address = address,
        RawWord = hw,
        Size = 2,
        IsThumb = true,
        Condition = ArmCondition.AL,
        Opcode = ArmOpcode.Unknown
    };
}
