//
// Copyright (c) 2010-2024 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System.Collections.Generic;

using Antmicro.Renode.Core;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public class RenesasRA4_GPIO : RenesasRA_GPIO
    {
        public RenesasRA4_GPIO(IMachine machine, int portNumber, int numberOfConnections, RenesasRA_GPIOMisc pfsMisc)
            : base(machine, portNumber, numberOfConnections, pfsMisc)
        {
            // Intentionally left blank
        }

        protected override List<InterruptOutput>[] PinInterruptOutputs => new List<InterruptOutput>[]
        {
            /* PORT0 */ new List<InterruptOutput>
            {
                new InterruptOutput(0,  IRQs[6]),
                new InterruptOutput(1,  IRQs[7]),
                new InterruptOutput(2,  IRQs[2]),
                new InterruptOutput(4,  IRQs[3]),
                new InterruptOutput(5,  IRQs[10]),
                new InterruptOutput(11, IRQs[15]),
                new InterruptOutput(15, IRQs[7]),
            },
            /* PORT1 */ new List<InterruptOutput>
            {
                new InterruptOutput(0,  IRQs[2]),
                new InterruptOutput(1,  IRQs[1]),
                new InterruptOutput(4,  IRQs[1]),
                new InterruptOutput(5,  IRQs[0]),
                new InterruptOutput(10, IRQs[3]),
                new InterruptOutput(11, IRQs[4]),
            },
            /* PORT2 */ new List<InterruptOutput>
            {
                new InterruptOutput(5,  IRQs[1]),
                new InterruptOutput(6,  IRQs[0]),
                new InterruptOutput(12, IRQs[3]),
                new InterruptOutput(13, IRQs[2]),
            },
            /* PORT3 */ new List<InterruptOutput>
            {
                new InterruptOutput(1,  IRQs[6]),
                new InterruptOutput(2,  IRQs[5]),
                new InterruptOutput(4,  IRQs[9]),
                new InterruptOutput(5,  IRQs[8]),
            },
            /* PORT4 */ new List<InterruptOutput>
            {
                new InterruptOutput(0,  IRQs[0]),
                new InterruptOutput(1,  IRQs[5]),
                new InterruptOutput(2,  IRQs[4]),
                new InterruptOutput(8,  IRQs[7]),
                new InterruptOutput(9,  IRQs[6]),
                new InterruptOutput(10, IRQs[5]),
                new InterruptOutput(11, IRQs[4]),
                new InterruptOutput(14, IRQs[9]),
                new InterruptOutput(15, IRQs[8]),
            },
            /* PORT5 */ new List<InterruptOutput>
            {
                new InterruptOutput(1,  IRQs[11]),
                new InterruptOutput(2,  IRQs[12]),
                new InterruptOutput(5,  IRQs[14]),
            },
            /* PORT6 */ new List<InterruptOutput>
            {
                // Intentionally left blank
            },
            /* PORT7 */ new List<InterruptOutput>
            {
                // Intentionally left blank
            },
            /* PORT8 */ new List<InterruptOutput>
            {
                // Intentionally left blank
            },
            /* PORT9 */ new List<InterruptOutput>
            {
                // Intentionally left blank
            },
            /* PORTA */ new List<InterruptOutput>
            {
                // Intentionally left blank
            },
            /* PORTB */ new List<InterruptOutput>
            {
                // Intentionally left blank
            },
        };
    }
}