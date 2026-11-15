namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    /// <summary>要求启动后先清空工位；稳定离场后才能为下一件产品生成新编号。</summary>
    internal sealed class ArrivalGate(int stableFrames)
    {
        private int _emptyFrames;
        private int _presentFrames;
        private Guid? _candidate;
        private long? _track;
        private bool _armed;

        public Guid? ItemId { get; private set; }
        public bool IsArmed => _armed;

        /// <summary>空场必须由全部配方确认，识别失败和多目标均不能作为离场依据。</summary>
        public bool Observe(bool empty, Guid? productId, long? trackId = null)
        {
            if (empty)
            {
                _presentFrames = 0;
                _candidate = null;
                if (++_emptyFrames >= stableFrames)
                {
                    _armed = true;
                    ItemId = null;
                }

                return false;
            }

            _emptyFrames = 0;
            if (!_armed)
            {
                return false;
            }

            if (ItemId is null)
            {
                ItemId = Guid.NewGuid();
            }

            if (_candidate != productId || _track != trackId)
            {
                _candidate = productId;
                _track = trackId;
                _presentFrames = 0;
            }

            if (++_presentFrames < stableFrames)
            {
                return false;
            }

            _armed = false;
            return true;
        }
    }
}
