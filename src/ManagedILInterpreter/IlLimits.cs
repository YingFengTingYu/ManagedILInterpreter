namespace ManagedILInterpreter
{
    /// <summary>Execution budget for one outermost guest call or host-driven work batch.</summary>
    public sealed class IlLimits
    {
        private const int DefaultCallDepth = 256;
        private const int HighestCallDepth = 512;

        public static IlLimits Default { get; } = new(1_000_000, TimeSpan.FromSeconds(1));

        public IlLimits(long maximumInstructions, TimeSpan maximumDuration)
            : this(maximumInstructions, maximumDuration, DefaultCallDepth)
        {
        }

        public IlLimits(long maximumInstructions, TimeSpan maximumDuration, int maximumCallDepth)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumInstructions);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCallDepth);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumCallDepth, HighestCallDepth);
            if (maximumDuration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumDuration));
            }

            MaximumInstructions = maximumInstructions;
            MaximumDuration = maximumDuration;
            MaximumCallDepth = maximumCallDepth;
        }

        public long MaximumInstructions { get; }
        public TimeSpan MaximumDuration { get; }

        /// <summary>Maximum nested guest calls. A host with insufficient execution stack may stop a call earlier.</summary>
        public int MaximumCallDepth { get; }
    }
}
