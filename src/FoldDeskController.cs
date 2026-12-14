using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        FoldDeskRoute foldDesk;
        ComboBox foldNic;
        Button foldAction,foldRemember;
        TextBlock foldState;
        int foldRequest;
        bool checkingFold;
        DateTime nextFoldCheck;
        string foldError;
        string foldSaved;

        void InitializeFoldDesk()
        {
            var panel=(Expander)view.Window.FindName("FoldDeskPanel");
            foldNic=(ComboBox)view.Window.FindName("FoldDeskNic");
            foldAction=(Button)view.Window.FindName("FoldDeskGrant");
            foldRemember=(Button)view.Window.FindName("FoldDeskRemember");
            foldState=(TextBlock)view.Window.FindName("FoldDeskState");
            panel.Expanded+=delegate{LoadFoldDeskAdapters();};
            foldNic.DropDownOpened+=delegate{LoadFoldDeskAdapters();};
            foldNic.SelectionChanged+=delegate{UpdateFoldDeskView();};
            foldAction.Click+=delegate{ChangeFoldDesk(false);};
            foldRemember.Click+=delegate{ChangeFoldDesk(true);};
            if(strictControls)
            {
                try {foldSaved=FoldDeskMemory.Read();if(foldSaved!=null)FoldDeskLogon.Resume(foldSaved);}
                catch(Exception ex){foldError=ex.GetBaseException().Message;}
            }
            UpdateFoldDeskView();
        }

        void LoadFoldDeskAdapters()
        {
            if(foldDesk!=null || checkingFold)return;
            var old=foldNic.SelectedItem as FoldDeskRoute.Adapter;
            try
            {
                var choices=FoldDeskRoute.Choices();
                foldNic.ItemsSource=choices;
                var id=foldSaved!=null?FoldDeskMemory.Adapter(foldSaved):old==null?Guid.Empty:old.Id;
                foldNic.SelectedItem=choices.FirstOrDefault(x=>x.Id==id);
                if(foldSaved==null)foldError=choices.Length==0?"未找到已连接的物理网卡。":null;
            }
            catch(Exception ex){foldNic.ItemsSource=null;foldError=ex.GetBaseException().Message;}
            UpdateFoldDeskView();
        }

        async void ChangeFoldDesk(bool remember)
        {
            if(!strictControls || exiting || closed)return;
            if(foldSaved!=null)
            {
                if(remember)return;
                try {FoldDeskLogon.Forget();foldSaved=FoldDeskMemory.Read();EndFoldDesk();LoadFoldDeskAdapters();}
                catch(Exception ex){foldError="撤销未完成，请重试。"+ex.GetBaseException().Message;UpdateFoldDeskView();}
                return;
            }
            if(checkingFold || (foldDesk!=null && !remember)){EndFoldDesk();return;}
            var adapter=foldDesk!=null?foldDesk.Selected:foldNic.SelectedItem as FoldDeskRoute.Adapter;
            if(!strictControls || exiting || closed || adapter==null || !FoldDeskRoute.ReleaseAvailable)return;
            int request=++foldRequest;
            checkingFold=true;foldError=null;UpdateFoldDeskView();
            FoldDeskRoute verified=null;
            try
            {
                verified=await Task.Run(()=>FoldDeskRoute.Verify(adapter.Id));
                if(request!=foldRequest || exiting || closed)return;
                if(remember)
                {
                    FoldDeskLogon.Remember(adapter.Id,verified.VerifiedDigest);
                    foldSaved=FoldDeskMemory.Encode(adapter.Id,verified.VerifiedDigest);
                    // An existing temporary grant bridges worker startup without interrupting that connection.
                }
                else
                {
                    verified.SetProtection(TunFence.GlobalBlocked());
                    foldDesk=verified;verified=null;
                }
            }
            catch(Exception ex){if(request==foldRequest) foldError=ex.GetBaseException().Message;}
            finally
            {
                if(verified!=null)verified.Dispose();
                if(request==foldRequest){checkingFold=false;UpdateFoldDeskView();}
            }
        }

        void RefreshFoldDesk(bool force=false)
        {
            if((foldDesk==null && foldSaved==null) || (!force && DateTime.UtcNow<nextFoldCheck))return;
            nextFoldCheck=DateTime.UtcNow.AddSeconds(2);
            try{
                if(foldSaved!=null)
                {
                    if(FoldDeskMemory.Read()!=foldSaved){foldSaved=FoldDeskMemory.Read();EndFoldDesk();}
                    else if(foldDesk!=null && (FoldDeskMemory.IsPermitted() || !TunFence.GlobalBlocked()))EndFoldDesk();
                }
                if(foldDesk!=null)foldDesk.SetProtection(TunFence.GlobalBlocked());
            }
            catch(Exception ex){EndFoldDesk();foldError=ex.GetBaseException().Message;}
            UpdateFoldDeskView();
        }

        void EndFoldDesk()
        {
            ++foldRequest;checkingFold=false;foldError=null;
            if(foldDesk!=null){foldDesk.Dispose();foldDesk=null;}
            UpdateFoldDeskView();
        }

        void UpdateFoldDeskView()
        {
            if(foldAction==null)return;
            foldNic.IsEnabled=foldSaved==null && foldDesk==null && !checkingFold;
            foldAction.IsEnabled=!closed && !exiting && (foldDesk!=null || foldSaved!=null || checkingFold ||
                (strictControls && FoldDeskRoute.ReleaseAvailable && foldNic.SelectedItem!=null));
            foldAction.Content=foldSaved!=null?"撤销并忘记":checkingFold?"取消校验":foldDesk!=null?"撤销直连":"允许本次直连";
            foldRemember.Visibility=foldSaved==null?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
            foldRemember.IsEnabled=strictControls && !closed && !exiting && !checkingFold && FoldDeskRoute.ReleaseAvailable &&
                (foldNic.SelectedItem!=null || foldDesk!=null);
            bool permitted=false,changed=false;
            if(foldSaved!=null)try{permitted=FoldDeskMemory.IsPermitted();changed=FoldDeskMemory.ReleaseChanged();}catch(UnauthorizedAccessException){}
            foldState.Text=foldError??(checkingFold?"正在核对 Windows 发行文件…":
                foldSaved!=null?(changed || FoldDeskMemory.Adapter(foldSaved)==Guid.Empty?"上次记住的发行版已变更。请撤销后重新确认。":
                    permitted?"已记住 · 此网卡上的远控直连已放行。":"已记住 · 登录后自动核对。出口保护开启且网卡就绪时放行。"):
                foldDesk!=null?(foldDesk.Permitted?"已放行 · ":"已就绪 · ")+foldDesk.Selected.Name+
                    (foldDesk.Permitted?"。撤销或退出助手后收回许可。":"。开启出口保护后生效。"):
                !FoldDeskRoute.ReleaseAvailable?"未启用 · 等待 Fold Desk 的 Windows 发行校验值。":
                foldNic.SelectedItem==null?"未启用 · 请选择主机实际使用的物理网卡。":"未启用 · 可以允许本次直连，也可以记住这台电脑。");
        }
    }
}
