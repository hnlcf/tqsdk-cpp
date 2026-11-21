/**
 * Minimal MessagePack decoder for the TQSDK WebSocket protocol.
 *
 * The server sends the same JSON-compatible message tree as the text protocol,
 * encoded with nlohmann/json's MessagePack writer. Keeping this decoder local
 * avoids adding a runtime dependency just for the optional binary stream.
 */
export function decodeMessagePack(input: Uint8Array): unknown {
  const view = new DataView(input.buffer, input.byteOffset, input.byteLength);
  let offset = 0;

  const need = (n: number) => {
    if (offset + n > input.length) throw new Error("truncated MessagePack");
  };
  const u8 = () => {
    need(1);
    return input[offset++];
  };
  const u16 = () => {
    need(2);
    const v = view.getUint16(offset);
    offset += 2;
    return v;
  };
  const u32 = () => {
    need(4);
    const v = view.getUint32(offset);
    offset += 4;
    return v;
  };
  const u64 = () => {
    need(8);
    const v = view.getBigUint64(offset);
    offset += 8;
    return Number(v);
  };
  const str = (length: number): string => {
    need(length);
    const bytes = input.subarray(offset, offset + length);
    offset += length;
    return new TextDecoder().decode(bytes);
  };
  const array = (length: number): unknown[] => {
    const out: unknown[] = [];
    for (let i = 0; i < length; i++) out.push(read());
    return out;
  };
  const map = (length: number): Record<string, unknown> => {
    const out: Record<string, unknown> = {};
    for (let i = 0; i < length; i++) {
      const key = read();
      out[typeof key === "string" ? key : String(key)] = read();
    }
    return out;
  };

  const read = (): unknown => {
    const tag = u8();
    if (tag <= 0x7f) return tag;
    if (tag >= 0xe0) return tag - 0x100;
    if ((tag & 0xf0) === 0x80) return map(tag & 0x0f);
    if ((tag & 0xf0) === 0x90) return array(tag & 0x0f);
    if ((tag & 0xe0) === 0xa0) return str(tag & 0x1f);
    switch (tag) {
      case 0xc0: return null;
      case 0xc2: return false;
      case 0xc3: return true;
      case 0xc4: return input.subarray(offset, (offset += u8()));
      case 0xc5: {
        const n = u16();
        need(n);
        const out = input.slice(offset, offset + n);
        offset += n;
        return out;
      }
      case 0xc6: {
        const n = u32();
        need(n);
        const out = input.slice(offset, offset + n);
        offset += n;
        return out;
      }
      case 0xca: {
        need(4);
        const v = view.getFloat32(offset);
        offset += 4;
        return v;
      }
      case 0xcb: {
        need(8);
        const v = view.getFloat64(offset);
        offset += 8;
        return v;
      }
      case 0xcc: return u8();
      case 0xcd: return u16();
      case 0xce: return u32();
      case 0xcf: return u64();
      case 0xd0: {
        need(1);
        const v = view.getInt8(offset);
        offset += 1;
        return v;
      }
      case 0xd1: {
        need(2);
        const v = view.getInt16(offset);
        offset += 2;
        return v;
      }
      case 0xd2: {
        need(4);
        const v = view.getInt32(offset);
        offset += 4;
        return v;
      }
      case 0xd3: return Number(view.getBigInt64((offset += 8) - 8));
      case 0xd9: return str(u8());
      case 0xda: return str(u16());
      case 0xdb: return str(u32());
      case 0xdc: return array(u16());
      case 0xdd: return array(u32());
      case 0xde: return map(u16());
      case 0xdf: return map(u32());
      default:
        throw new Error(`unsupported MessagePack tag 0x${tag.toString(16)}`);
    }
  };

  const value = read();
  if (offset !== input.length) throw new Error("trailing MessagePack bytes");
  return value;
}
