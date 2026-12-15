using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.Plugin;

namespace GatherBuddy.AutoGather
{
    public partial class AutoGather
    {
        // 登出回呼跑在遊戲的登出流程裡：只記旗標，停用（含一連串 IPC）留到下一幀 DoAutoGather 開頭做。
        private bool _logoutPending;
        private bool _logoutStopNoticePending;

        private void OnLogout(int type, int code)
            => _logoutPending = true;

        private void HandlePendingLogout()
        {
            if (!_logoutPending)
                return;
            _logoutPending = false;

            switch (LogoutRules.OnLogout(_enabled, GatherBuddy.Config.AutoGatherConfig.AutoRetainerMultiMode, Waiting))
            {
                case LogoutRules.Decision.KeepForAutoRetainer:
                    GatherBuddy.Log.Information("[AutoGather] 登出時正讓位給 AutoRetainer 多角色模式，保留自動採集啟用（換角後接續）");
                    break;
                case LogoutRules.Decision.Stop:
                    GatherBuddy.Log.Information("[AutoGather] 登出時停止自動採集；登入後不會自動開始");
                    Enabled                  = false;
                    _logoutStopNoticePending = true;
                    break;
            }
        }

        // 標題畫面印的聊天訊息不保證看得到 ⇒ 提示留到下次登入。
        private void OnLogin()
        {
            if (!_logoutStopNoticePending)
                return;
            _logoutStopNoticePending = false;
            Communicator.Print("[GatherBuddy Reborn] 上次登出時已停止自動採集，登入後不會自動開始；要繼續請重新開啟。");
        }
    }
}
