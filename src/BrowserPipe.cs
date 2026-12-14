using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexLink
{
    // Browser control is private to the job. No debugging TCP port or persistent extension.
    internal sealed class BrowserPipe : IDisposable
    {
        readonly AnonymousPipeServerStream send=new AnonymousPipeServerStream(PipeDirection.Out,HandleInheritability.Inheritable);
        readonly AnonymousPipeServerStream receive=new AnonymousPipeServerStream(PipeDirection.In,HandleInheritability.Inheritable);
        readonly Dictionary<int,TaskCompletionSource<Dictionary<string,object>>> pending=new Dictionary<int,TaskCompletionSource<Dictionary<string,object>>>();
        readonly SemaphoreSlim writer=new SemaphoreSlim(1);
        readonly object gate=new object();
        int sequence;
        bool closed;
        internal event Action<string,string,Dictionary<string,object>> Event;
        internal static string Text(Dictionary<string,object> data,string key)
        { object value;return data!=null && data.TryGetValue(key,out value)?value as string:null; }
        internal static Dictionary<string,object> Object(Dictionary<string,object> data,string key)
        { object value;return data!=null && data.TryGetValue(key,out value)?value as Dictionary<string,object>:null; }

        internal ManagedSession Launch(string image,string args,string directory,IDictionary<string,string> environment)
        {
            var childRead=send.ClientSafePipeHandle.DangerousGetHandle();
            var childWrite=receive.ClientSafePipeHandle.DangerousGetHandle();
            string flags="--remote-debugging-pipe --remote-debugging-io-pipes="+childRead.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)+","+
                childWrite.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)+" ";
            var job=ManagedSession.StartWithPipes(image,flags+args,directory,environment,childRead,childWrite);
            try
            {
                send.DisposeLocalCopyOfClientHandle();receive.DisposeLocalCopyOfClientHandle();
                Task.Factory.StartNew(ReadLoop,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
                return job;
            }
            catch {job.Dispose();throw;}
        }

        internal async Task<Dictionary<string,object>> Call(string method,object parameters,string session=null)
        {
            int id=Interlocked.Increment(ref sequence);
            var completion=new TaskCompletionSource<Dictionary<string,object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var packet=new Dictionary<string,object>{{"id",id},{"method",method},{"params",parameters??new object()}};
            if(session!=null) packet.Add("sessionId",session);
            var bytes=Encoding.UTF8.GetBytes(new JavaScriptSerializer{MaxJsonLength=8*1024*1024}.Serialize(packet)+"\0");
            lock(gate){if(closed) throw new IOException("浏览器专用管道已关闭。");pending.Add(id,completion);}
            using(var budget=new CancellationTokenSource(method=="Page.navigate"?35000:12000))
            using(budget.Token.Register(()=>completion.TrySetCanceled()))
            try
            {
                await writer.WaitAsync(budget.Token).ConfigureAwait(false);
                try {await send.WriteAsync(bytes,0,bytes.Length,budget.Token).ConfigureAwait(false);}
                finally {writer.Release();}
                return await completion.Task.ConfigureAwait(false);
            }
            finally {lock(gate)pending.Remove(id);}
        }

        void ReadLoop()
        {
            try
            {
                var json=new JavaScriptSerializer{MaxJsonLength=8*1024*1024};
                var buffer=new byte[16384];
                using(var message=new MemoryStream())
                {
                    int read;
                    while((read=receive.Read(buffer,0,buffer.Length))>0)
                    {
                        int start=0;
                        while(start<read)
                        {
                            int end=Array.IndexOf(buffer,(byte)0,start,read-start);
                            int count=(end<0?read:end)-start;
                            if(message.Length+count>8*1024*1024) throw new InvalidDataException();
                            message.Write(buffer,start,count);
                            if(end<0) break;
                            var data=json.Deserialize<Dictionary<string,object>>(Encoding.UTF8.GetString(message.GetBuffer(),0,(int)message.Length));
                            message.SetLength(0);start=end+1;
                            object id;
                            if(data.TryGetValue("id",out id))
                            {
                                TaskCompletionSource<Dictionary<string,object>> wait;
                                lock(gate)pending.TryGetValue(Convert.ToInt32(id),out wait);
                                if(wait==null) continue;
                                if(data.ContainsKey("error")) wait.TrySetException(new IOException("浏览器未接受本次操作。"));
                                else wait.TrySetResult(Object(data,"result"));
                            }
                            else
                            {
                                var notify=Event;
                                if(notify!=null) notify(Text(data,"method"),Text(data,"sessionId"),Object(data,"params"));
                            }
                        }
                    }
                }
            }
            catch(IOException){} catch(ObjectDisposedException){} catch(InvalidOperationException){} catch(ArgumentException){}
            finally {ClosePending();}
        }

        void ClosePending()
        {
            lock(gate)
            {
                closed=true;
                foreach(var entry in pending.Values) entry.TrySetException(new IOException("浏览器专用管道已关闭。"));
                pending.Clear();
            }
        }
        public void Dispose(){ClosePending();send.Dispose();receive.Dispose();}
    }
}
