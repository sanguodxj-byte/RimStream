namespace RimStream.Net;

public enum PacketType : byte
{
    Hello = 1,
    Welcome = 2,
    MeshDefine = 10,
    TextureDefine = 11,
    MaterialDefine = 12,
    FrameSnapshot = 20,
    ClientCamera = 30,
    Ping = 40,
    Pong = 41
}
