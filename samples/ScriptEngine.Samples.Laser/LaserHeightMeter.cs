using System;

namespace Samples.Laser
{
    /// <summary>激光测高仪（模拟）。</summary>
    public sealed class LaserHeightMeter
    {
        private readonly Random _random = new Random(1);

        /// <summary>标称高度，单位毫米。</summary>
        public double Nominal { get; set; } = 12.5;

        /// <summary>测一次高度。</summary>
        /// <param name="x">测量点 X，单位毫米。</param>
        /// <param name="y">测量点 Y，单位毫米。</param>
        /// <returns>高度，单位毫米。</returns>
        public double Measure(double x, double y) => Nominal + 0.001 * (x - y) + (_random.NextDouble() - 0.5) * 0.02;
    }
}
