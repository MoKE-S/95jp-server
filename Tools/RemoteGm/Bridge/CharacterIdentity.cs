// 游戏会在实际账号owner内复验同一ID，不用名字猜测请求归属。
internal sealed record GmCharacter(int Id, string Account, string Name);
