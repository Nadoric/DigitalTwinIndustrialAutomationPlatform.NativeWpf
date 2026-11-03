namespace DigitalTwinIndustrialAutomationPlatform.Services
{
    /// <summary>普通后台任务共用退出宽限期；已开始的持久化操作必须完成。</summary>
    public sealed class ShutdownCoordinator
    {
        private readonly object _gate = new();
        private readonly HashSet<Task> _writes = [];
        private bool _sealed;

        /// <summary>
        /// 登记并等待一项需要在退出前完成的持久化工作。
        /// </summary>
        /// <remarks>
        /// 退出协调器封闭后拒绝新写入；无论写入成功或异常，都在最终清理中移除跟踪项。
        /// </remarks>
        /// <param name="write">需要登记并等待完成的数据写入回调。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        public async Task RunWriteAsync(Func<Task> write)
        {
            var finished =
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_sealed)
                {
                    throw new OperationCanceledException("程序正在退出，不再启动新的写入。");
                }

                _writes.Add(finished.Task);
            }

            try
            {
                await write().ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _writes.Remove(finished.Task);
                    finished.TrySetResult();
                }
            }
        }

        /// <summary>
        /// 同时等待普通工作任务，并在期限后继续等待重要写入完成。
        /// </summary>
        /// <remarks>
        /// 普通任务共享同一宽限期，超时只影响返回状态；已经登记的持久化操作不受该期限截断。
        /// </remarks>
        /// <param name="workers">退出时需要共同等待的普通后台任务集合。</param>
        /// <param name="grace">普通后台任务共用的最大退出等待时间。</param>
        /// <returns>普通工作均在宽限期内结束时为真；无论返回值如何，重要写入均已等待。</returns>
        public async Task<bool> FinishAsync(IEnumerable<Task?> workers, TimeSpan grace)
        {
            var all = Task.WhenAll(workers.Where(t => t is not null).Select(t => ObserveAsync(t!)));
            var stopped = true;
            try
            {
                await all.WaitAsync(grace);
            }
            catch (TimeoutException)
            {
                stopped = false;
            } // 原生取帧可阻塞，不在 UI 线程并发释放设备。

            Task[] writes;
            lock (_gate)
            {
                _sealed = true;
                writes = _writes.ToArray();
            }

            await Task.WhenAll(writes);
            return stopped;
        }

        /// <summary>
        /// 观察普通工作任务结束并消费其异常状态。
        /// </summary>
        /// <remarks>
        /// 原任务负责向用户报告失败，退出阶段只需要确认完成，避免取消或已报告异常打断资源清理。
        /// </remarks>
        /// <param name="task">需要观察结束状态的后台任务。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private static async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            { /* 原任务持有自己的错误处理；退出阶段只观察其完成。 */
            }
        }
    }
}
