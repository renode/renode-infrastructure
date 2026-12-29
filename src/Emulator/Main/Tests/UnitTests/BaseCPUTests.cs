//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Time;
using Antmicro.Renode.UnitTests.Mocks;

using NUnit.Framework;

namespace Antmicro.Renode.UnitTests
{
    [TestFixture]
    public class BaseCPUTests
    {
        [Test]
        public void ShouldNotSkipTimeAfterReset()
        {
            using(var machine = new Machine())
            using(var cpu = new EmptyCPU(machine))
            {
                cpu.SkipTime(TimeInterval.FromMilliseconds(500));
                Assert.Greater(cpu.SkipInstructions, 0);

                cpu.Reset();
                Assert.AreEqual(0, cpu.SkipInstructions);
            }
        }
    }
}
