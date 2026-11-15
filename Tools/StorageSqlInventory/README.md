定级：二级（只读源码盘点，不修改存储或运行状态）。

# 存储SQL盘点

```text
dotnet build Tools/StorageSqlInventory/StorageSqlInventory.csproj -c Release --nologo -m:1
dotnet Tools/StorageSqlInventory/bin/Release/net10.0/StorageSqlInventory.dll <源码目录> <新JSON文件>
```

通过Roslyn解析真实CommandText赋值和事务/owner调用，输出来源路径、成员、行号、源码指纹与参数候选。注释不产生SQL命中；条件和switch表达式分支逐项记录。常量文本、动态模板和未解析表达式分别标记，辅助方法拼装的SQL仍需核调用链。输出不是实际执行SQL、完整可达性或持锁/往返测量证明。

JSON可能包含源码中的配置/字符串，应留在任务audit，提交源码不提交盘点输出。不得将模板当作可执行SQL或用于运行时方言翻译。
