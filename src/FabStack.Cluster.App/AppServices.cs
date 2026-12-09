using FabStack.Cluster.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace FabStack.Cluster.App
{
    public static class AppServices
    {
        // 화면 계층 등록. IClusterSession(장비 창구)과 저장소·조회(DB)는 실행 파일 쪽이 등록한다
        public static IServiceCollection AddClusterViewModels(this IServiceCollection services)
        {
            services.AddSingleton(provider => new MainViewModel(provider.GetRequiredService<IClusterSession>(),
                                                                provider.GetRequiredService<IRecipeRepository>(),
                                                                provider.GetRequiredService<ILotRecipeRepository>(),
                                                                provider.GetRequiredService<IHistoryQueries>(),
                                                                prompt: provider.GetService<IUserPrompt>()));
            return services;
        }
    }
}
