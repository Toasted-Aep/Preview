using System.Text;

namespace PreviewClone.Vision.Tests.TestSupport;

/// <summary>
/// A minimal hand-written protobuf encoder for ONNX <c>ModelProto</c> (IR 8, opset 13), enough to build tiny float32 test graphs
/// without any model file or download.
/// </summary>
internal sealed class OnnxModelBuilder
{
    private readonly List<byte[]> _nodes = [];
    private readonly List<byte[]> _inputs = [];
    private readonly List<byte[]> _outputs = [];
    private readonly List<byte[]> _initializers = [];

    public OnnxModelBuilder Input(string name, params long[] dims)
    {
        _inputs.Add(ValueInfo(name, dims));
        return this;
    }

    public OnnxModelBuilder Output(string name, params long[] dims)
    {
        _outputs.Add(ValueInfo(name, dims));
        return this;
    }

    public OnnxModelBuilder Scalar(string name, float value)
    {
        var t = new Proto();
        t.String(8, name);
        t.Int(2, 1); // FLOAT
        t.Bytes(9, BitConverter.GetBytes(value));
        _initializers.Add(t.ToArray());
        return this;
    }

    public OnnxModelBuilder Node(string op, string[] inputs, string[] outputs, long[]? axes = null, long? keepDims = null)
    {
        var n = new Proto();
        foreach (var i in inputs)
        {
            n.String(1, i);
        }

        foreach (var o in outputs)
        {
            n.String(2, o);
        }

        n.String(3, op + "_" + _nodes.Count);
        n.String(4, op);
        if (axes is not null)
        {
            var a = new Proto();
            a.String(1, "axes");
            foreach (var ax in axes)
            {
                a.Int(8, ax);
            }

            a.Int(20, 7); // INTS
            n.Message(5, a);
        }

        if (keepDims is { } k)
        {
            var a = new Proto();
            a.String(1, "keepdims");
            a.Int(3, k);
            a.Int(20, 2); // INT
            n.Message(5, a);
        }

        _nodes.Add(n.ToArray());
        return this;
    }

    public byte[] Build()
    {
        var graph = new Proto();
        foreach (var n in _nodes)
        {
            graph.Bytes(1, n);
        }

        graph.String(2, "test");
        foreach (var t in _initializers)
        {
            graph.Bytes(5, t);
        }

        foreach (var i in _inputs)
        {
            graph.Bytes(11, i);
        }

        foreach (var o in _outputs)
        {
            graph.Bytes(12, o);
        }

        var opset = new Proto();
        opset.String(1, string.Empty);
        opset.Int(2, 13);
        var model = new Proto();
        model.Int(1, 8);
        model.String(2, "PreviewClone.Vision.Tests");
        model.Message(7, graph);
        model.Message(8, opset);
        return model.ToArray();
    }

    /// <summary>image [1,3,h,w] → Sigmoid(ReduceMean(image, axis 1) × gain) → mask [1,1,h,w].</summary>
    public static byte[] MeanSigmoidMask(int width, int height, float gain = 10f, string input = "image", string output = "mask")
        => new OnnxModelBuilder()
            .Input(input, 1, 3, height, width)
            .Scalar("gain", gain)
            .Node("ReduceMean", [input], ["mean"], axes: [1], keepDims: 1)
            .Node("Mul", ["mean", "gain"], ["scaled"])
            .Node("Sigmoid", ["scaled"], [output])
            .Output(output, 1, 1, height, width)
            .Build();

    private static byte[] ValueInfo(string name, long[] dims)
    {
        var shape = new Proto();
        foreach (var d in dims)
        {
            var dim = new Proto();
            if (d >= 0)
            {
                dim.Int(1, d);
            }
            else
            {
                dim.String(2, "d" + Math.Abs(d));
            }

            shape.Message(1, dim);
        }

        var tensorType = new Proto();
        tensorType.Int(1, 1); // FLOAT
        tensorType.Message(2, shape);
        var type = new Proto();
        type.Message(1, tensorType);
        var info = new Proto();
        info.String(1, name);
        info.Message(2, type);
        return info.ToArray();
    }

    private sealed class Proto
    {
        private readonly MemoryStream _stream = new();

        public void Int(int field, long value)
        {
            Varint(((ulong)field << 3) | 0);
            Varint(unchecked((ulong)value));
        }

        public void String(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

        public void Message(int field, Proto message) => Bytes(field, message.ToArray());

        public void Bytes(int field, byte[] value)
        {
            Varint(((ulong)field << 3) | 2);
            Varint((ulong)value.Length);
            _stream.Write(value);
        }

        public byte[] ToArray() => _stream.ToArray();

        private void Varint(ulong value)
        {
            while (value >= 0x80)
            {
                _stream.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }

            _stream.WriteByte((byte)value);
        }
    }
}
