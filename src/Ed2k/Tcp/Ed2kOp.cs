namespace Mula.Ed2k.Tcp;

/// <summary>Cabeceras y opcodes TCP cliente-cliente (include/protocol/ed2k/Client2Client/TCP.h de aMule).</summary>
public static class Ed2kOp
{
    public const byte EdonkeyProt = 0xE3, EmuleProt = 0xC5, PackedProt = 0xD4;

    // OP_EDONKEYPROT
    public const byte Hello = 0x01, SendingPart = 0x46, RequestParts = 0x47, FileReqAnsNoFile = 0x48, EndOfDownload = 0x49,
        HelloAnswer = 0x4C, SetReqFileId = 0x4F, FileStatus = 0x50, HashSetRequest = 0x51, HashSetAnswer = 0x52,
        StartUploadReq = 0x54, AcceptUploadReq = 0x55, CancelTransfer = 0x56, OutOfPartReqs = 0x57,
        RequestFileName = 0x58, ReqFileNameAnswer = 0x59, QueueRank = 0x5C,
        AskSharedFiles = 0x4A, AskSharedDirs = 0x5D, AskSharedFilesDir = 0x5E, AskSharedDeniedAns = 0x61;

    // OP_EMULEPROT
    public const byte EmuleInfo = 0x01, EmuleInfoAnswer = 0x02, CompressedPart = 0x40, QueueRanking = 0x60,
        CompressedPartI64 = 0xA1, SendingPartI64 = 0xA2, RequestPartsI64 = 0xA3,
        RequestSources = 0x81, AnswerSources = 0x82,
        PublicIpReq = 0x97, PublicIpAnswer = 0x98, KadFwTcpCheckAck = 0xA8;

    public const uint BlockSize = 184_320; // EMBLOCKSIZE
}

/// <summary>Etiquetas del saludo (include/tags/ClientTags.h).</summary>
public static class Ed2kClientTag
{
    public const byte Name = 0x01, Port = 0x0F, Version = 0x11, EmuleCompatOptions = 0xEF, EmuleUdpPorts = 0xF9,
        EmuleMiscOptions1 = 0xFA, EmuleVersion = 0xFB, EmuleMiscOptions2 = 0xFE, ModVersion = 0x55;

    public const uint EdonkeyVersion = 0x3C;
}
