using System;

namespace MbMultiplayer.Core.Replication
{
    /// <summary>
    /// Maps campaign map coordinates to 16-bit integers. For Calradia (~1000 units across) one step
    /// is ~0.015 units, far below anything visible on the map.
    /// </summary>
    public readonly struct PositionQuantizer
    {
        private readonly float _minX, _minY, _scaleX, _scaleY;

        public PositionQuantizer(float minX, float minY, float maxX, float maxY)
        {
            if (maxX <= minX || maxY <= minY) throw new ArgumentException("empty map bounds");
            _minX = minX;
            _minY = minY;
            _scaleX = ushort.MaxValue / (maxX - minX);
            _scaleY = ushort.MaxValue / (maxY - minY);
        }

        public ushort QuantizeX(float x) => Quantize(x, _minX, _scaleX);

        public ushort QuantizeY(float y) => Quantize(y, _minY, _scaleY);

        public float DequantizeX(ushort q) => _minX + q / _scaleX;

        public float DequantizeY(ushort q) => _minY + q / _scaleY;

        /// <summary>Largest error introduced by quantization, in map units.</summary>
        public float MaxErrorX => 0.5f / _scaleX;

        public float MaxErrorY => 0.5f / _scaleY;

        private static ushort Quantize(float value, float min, float scale)
        {
            float q = (value - min) * scale;
            if (q <= 0f) return 0;
            if (q >= ushort.MaxValue) return ushort.MaxValue;
            return (ushort)(q + 0.5f);
        }
    }
}
