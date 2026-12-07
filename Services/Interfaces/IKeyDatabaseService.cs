using System.Collections.Generic;
using PressViewer.Models;

namespace PressViewer.Services.Interfaces;

public interface IKeyDatabaseService
{
    /// <summary>入队一条按键记录；真正的写盘由后台批量完成，调用方（钩子回调）不会被 IO 阻塞。</summary>
    void EnqueueKeyPress(KeyPressRecord record);

    void SaveKeyPress(KeyPressRecord record);
    Dictionary<string, int> GetKeyCounts();
    Dictionary<string, int> GetKeyCounts(DateTime? from, DateTime? to);
}
