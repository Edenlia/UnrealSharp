#include "UnrealSharpCore.h"
#include "CoreMinimal.h"
#include "CSManager.h"
#include "CSDialogUtilities.h"
#include "CSDotnetUtilties.h"
#include "Misc/ScopedSlowTask.h"
#include "Properties/CSPropertyGeneratorManager.h"
#include "Modules/ModuleManager.h"
#include "Runtime/CSRuntimeHost.h"
#include "Runtime/CSRuntimeHostFactory.h"

#define LOCTEXT_NAMESPACE "FUnrealSharpCoreModule"

DEFINE_LOG_CATEGORY(LogUnrealSharp);

FUnrealSharpCoreModule::FUnrealSharpCoreModule() = default;
FUnrealSharpCoreModule::~FUnrealSharpCoreModule() = default;

ECSRuntimeKind FUnrealSharpCoreModule::GetRuntimeKind() const
{
	check(RuntimeHost);
	return RuntimeHost->GetKind();
}

FCSRuntimeCapabilities FUnrealSharpCoreModule::GetRuntimeCapabilities() const
{
	check(RuntimeHost);
	return RuntimeHost->GetCapabilities();
}

void FUnrealSharpCoreModule::StartupModule()
{
#if WITH_EDITOR
	FScopedSlowTask Progress(4, LOCTEXT("CSharpStartup", "Starting UnrealSharp"), UnrealSharp::Dialogs::CanShowEditorUI());
	Progress.Visibility = ESlowTaskVisibility::Important;
	auto BeginStage = [&Progress](const FText& Message)
	{
		Progress.EnterProgressFrame(1, Message);
		Progress.ForceRefresh();
		UE_LOG(LogUnrealSharp, Display, TEXT("%s"), *Message.ToString());
	};

	BeginStage(LOCTEXT("VerifyCSharpEnvironment", "[1/4] UnrealSharp: Checking the C# environment"));
	while (!UnrealSharp::DotNetUtilities::VerifyCSharpEnvironment())
	{
		if (!UnrealSharp::Dialogs::CanShowEditorUI())
		{
			UE_LOG(LogUnrealSharp, Error, TEXT("UnrealSharp initialization failed. No interactive dialog is available; exiting with status 1."));
			FPlatformMisc::RequestExitWithStatus(true, 1);
			return;
		}

		if (IsEngineExitRequested())
		{
			return;
		}
	}

	// Compile errors must not block the Editor; they are shown in the C# Compile Log once the Editor is up.
	BeginStage(LOCTEXT("BuildUserSolution", "[2/4] UnrealSharp: Checking and building C# projects"));
	if (!UnrealSharp::DotNetUtilities::BuildUserSolution())
	{
		if (!UnrealSharp::Dialogs::CanShowEditorUI())
		{
			UE_LOG(LogUnrealSharp, Error, TEXT("C# startup build failed in unattended mode; exiting with status 1."));
			FPlatformMisc::RequestExitWithStatus(true, 1);
			return;
		}
		UE_LOG(LogUnrealSharp, Warning, TEXT("C# build failed; continuing to start with the last successfully built assemblies. See the C# Compile Log for errors."));
	}

	BeginStage(LOCTEXT("InitializeManagedRuntime", "[3/4] UnrealSharp: Starting the managed runtime"));
#endif
	
	RuntimeHost = UnrealSharp::RuntimeHostFactory::CreateRuntimeHost();
	if (!RuntimeHost || !RuntimeHost->Initialize())
	{
		return;
	}
	
#if WITH_EDITOR
	BeginStage(LOCTEXT("InitializeManager", "[4/4] UnrealSharp: Loading C# assemblies"));
#endif
	UCSManager::Get().Initialize();
#if WITH_EDITOR
	Progress.EnterProgressFrame(0);
#endif
}

void FUnrealSharpCoreModule::ShutdownModule()
{
	FCSPropertyGeneratorManager::Shutdown();
	if (RuntimeHost) RuntimeHost->Shutdown();
}

#undef LOCTEXT_NAMESPACE
	
IMPLEMENT_MODULE(FUnrealSharpCoreModule, UnrealSharpCore)
