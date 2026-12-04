using AutoMapper;
using Gml.Dto.Player;
using Gml.Models.User;

namespace Gml.Web.Api.Core.MappingProfiles;

public class PlayerMapper : Profile
{
    public PlayerMapper()
    {
        CreateMap<AuthUser, PlayerReadDto>();
        CreateMap<AuthUser, ExtendedPlayerReadDto>()
            // filled by the players handler, which sees all accounts
            .ForMember(d => d.LinkedAccounts, o => o.Ignore())
            .ForMember(d => d.HwidAccountsCount, o => o.Ignore())
            .ForMember(d => d.ExceedsAccountLimit, o => o.Ignore());
        CreateMap<AuthUser, PlayerTextureDto>();
        CreateMap<AuthUserHistory, AuthUserHistoryDto>();
        CreateMap<ServerJoinHistory, ServerJoinHistoryDto>();
    }
}