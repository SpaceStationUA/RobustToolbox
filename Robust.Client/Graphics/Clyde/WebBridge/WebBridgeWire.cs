using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Robust.Client.Graphics.Clyde
{
    /// <summary>
    /// Frozen GWGP v1 message type constants shared by the WebBridge server/backend/audio.
    /// </summary>
    internal static class WebBridgeMsg
    {
        public const byte Bundle = 0x00;
        public const byte Hello = 0x01;
        public const byte DefineTexture = 0x02;
        public const byte UpdateTextureSub = 0x03;
        public const byte DisposeTexture = 0x04;
        public const byte DefineRt = 0x05;
        public const byte ResizeRt = 0x06;
        public const byte DisposeRt = 0x07;
        public const byte DefineShader = 0x08;
        public const byte RegisterStencil = 0x09;
        public const byte CopyTexture = 0x0A;
        public const byte FrameBegin = 0x0B;
        public const byte ExecCommands = 0x0C;
        public const byte FramePresent = 0x0D;
        public const byte AudioDefine = 0x10;
        public const byte AudioPlay = 0x11;
        public const byte AudioUpdate = 0x12;
        public const byte AudioStop = 0x13;
        public const byte AudioListener = 0x14;
        public const byte CursorSet = 0x15;
        public const byte Pong = 0x16;
        public const byte ExecCommandsDeflate = 0x1C;
        public const byte BundleDeflate = 0x1D;
        public const byte DefineGeomCache = 0x1E;
        public const byte ExecCommandsCached = 0x1F;

        public const byte HelloClient = 0x81;
        public const byte Resize = 0x82;
        public const byte KeyEvent = 0x83;
        public const byte TextInput = 0x84;
        public const byte MouseMove = 0x85;
        public const byte MouseButton = 0x86;
        public const byte MouseWheel = 0x87;
        public const byte Focus = 0x88;
        public const byte FrameAck = 0x89;
        public const byte ClipboardPaste = 0x8A;
        public const byte Ping = 0x8B;
    }

    internal static class WebBridgeClientCaps
    {
        public const uint BundleDeflate = 1u << 4;
        public const uint GeomCache = 1u << 5;
    }

    internal static class WebBridgeTextureFormat
    {
        public const byte Rgba32 = 0;
        public const byte A8 = 1;
        public const byte L8 = 2;
        public const byte R8 = 3;
        public const byte Rgba32Srgb = 4;
    }

    internal static class WebBridgeTextureDelivery
    {
        public const byte Blank = 0;
        public const byte CdnWebp = 1;
        public const byte InlineWebp = 2;
        public const byte InlineRaw = 3;
    }

    internal static class WebBridgeShaderDelivery
    {
        public const byte CdnWgsl = 0;
        public const byte InlineWgsl = 1;
    }

    internal static class WebBridgeAudioMode
    {
        public const byte CdnOpus = 0;
        public const byte CdnOgg = 1;
        public const byte InlineOpus = 2;
    }

    /// <summary>
    /// Small little-endian writer matching the frozen wire format.
    /// </summary>
    internal sealed class WireWriter
    {
        private readonly MemoryStream _stream;

        public WireWriter(int capacity = 64)
        {
            _stream = new MemoryStream(Math.Max(16, capacity));
        }

        public int Length => (int) _stream.Length;

        public WireWriter U8(byte value)
        {
            _stream.WriteByte(value);
            return this;
        }

        public WireWriter U16(ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
            _stream.Write(buf);
            return this;
        }

        public WireWriter U32(uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            _stream.Write(buf);
            return this;
        }

        public WireWriter U64(ulong value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
            _stream.Write(buf);
            return this;
        }

        public WireWriter F32(float value)
        {
            U32(BitConverter.SingleToUInt32Bits(value));
            return this;
        }

        public WireWriter Bytes(ReadOnlySpan<byte> bytes)
        {
            _stream.Write(bytes);
            return this;
        }

        public WireWriter String16(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > ushort.MaxValue)
                throw new ArgumentException("string16 is too long", nameof(value));
            U16((ushort) bytes.Length);
            _stream.Write(bytes);
            return this;
        }

        public WireWriter String32(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            U32((uint) bytes.Length);
            _stream.Write(bytes);
            return this;
        }

        public byte[] ToArray() => _stream.ToArray();
    }

    internal static class WebBridgeWireUtil
    {
        public static byte[] BuildBundle(IReadOnlyList<byte[]> messages)
        {
            var total = 5;
            for (var i = 0; i < messages.Count; i++)
                total += 4 + messages[i].Length;

            var writer = new WireWriter(total);
            writer.U8(WebBridgeMsg.Bundle);
            writer.U32((uint) messages.Count);
            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                writer.U32((uint) message.Length);
                writer.Bytes(message);
            }

            return writer.ToArray();
        }

        public static byte[] DeflateRaw(ReadOnlySpan<byte> data)
        {
            using var output = new MemoryStream();
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(data);
            }

            return output.ToArray();
        }

        public static byte[] DeflateRawFast(ReadOnlySpan<byte> data)
        {
            using var output = new MemoryStream();
            using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write(data);
            }

            return output.ToArray();
        }

        public static byte[] DeflateRawOptimal(ReadOnlySpan<byte> input)
        {
            using var output = new MemoryStream();
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(input);
            }

            return output.ToArray();
        }

        public static byte[] MakePong(ulong timestampMs)
        {
            var writer = new WireWriter(10);
            writer.U8(WebBridgeMsg.Pong);
            writer.U64(timestampMs);
            return writer.ToArray();
        }

        public static byte[] MakeCursorSet(byte shape)
        {
            return new WireWriter(2).U8(WebBridgeMsg.CursorSet).U8(shape).ToArray();
        }

        public static byte[] MakeHello(ushort pixelW, ushort pixelH, string username, string assetBaseUrl = "/assets")
        {
            var writer = new WireWriter(64);
            writer.U8(WebBridgeMsg.Hello);
            writer.U16(1); // protocol version
            writer.U16(pixelW);
            writer.U16(pixelH);
            writer.U16(0); // flags reserved (0)
            writer.String16(assetBaseUrl);
            writer.String16(username);
            return writer.ToArray();
        }
    }

    internal enum WebBridgeInputKind : byte
    {
        Resize = 0,
        Key = 1,
        Text = 2,
        MouseMove = 3,
        MouseButton = 4,
        MouseWheel = 5,
        Focus = 6,
        ClipboardPaste = 7,
    }

    internal readonly struct WebBridgeInputEvent
    {
        public readonly WebBridgeInputKind Kind;
        public readonly int A;
        public readonly int B;
        public readonly float X;
        public readonly float Y;
        public readonly float Z;
        public readonly float W;
        public readonly string? Text;

        private WebBridgeInputEvent(WebBridgeInputKind kind, int a = 0, int b = 0, float x = 0, float y = 0, float z = 0, float w = 0, string? text = null)
        {
            Kind = kind;
            A = a;
            B = b;
            X = x;
            Y = y;
            Z = z;
            W = w;
            Text = text;
        }

        public static WebBridgeInputEvent Resize(int width, int height, float dpr)
            => new(WebBridgeInputKind.Resize, width, height, dpr);

        public static WebBridgeInputEvent Key(int state, int robustKey, int modifiers)
            => new(WebBridgeInputKind.Key, state, robustKey, modifiers);

        public static WebBridgeInputEvent TextInput(string text)
            => new(WebBridgeInputKind.Text, text: text);

        public static WebBridgeInputEvent MouseMove(float x, float y)
            => new(WebBridgeInputKind.MouseMove, x: x, y: y);

        public static WebBridgeInputEvent MouseButton(int button, bool down, float x, float y)
            => new(WebBridgeInputKind.MouseButton, button, down ? 1 : 0, x, y);

        public static WebBridgeInputEvent MouseWheel(float dx, float dy, float x, float y)
            => new(WebBridgeInputKind.MouseWheel, x: dx, y: dy, z: x, w: y);

        public static WebBridgeInputEvent Focus(bool focused)
            => new(WebBridgeInputKind.Focus, focused ? 1 : 0);

        public static WebBridgeInputEvent ClipboardPaste(string text)
            => new(WebBridgeInputKind.ClipboardPaste, text: text);
    }
}
