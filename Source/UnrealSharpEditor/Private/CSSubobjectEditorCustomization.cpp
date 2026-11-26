#include "CSSubobjectEditorCustomization.h"

#include "CSSourceCodeNavigation.h"
#include "Editor/UnrealEdEngine.h"
#include "Preferences/UnrealEdOptions.h"
#include "ReflectionData/CSClassReflectionData.h"
#include "SourceCodeNavigation.h"
#include "SubobjectData.h"
#include "Types/CSBlueprint.h"
#include "Types/CSClass.h"
#include "UnrealEdGlobals.h"

#if UE_VERSION_OLDER_THAN(5, 7, 0)
#include "Framework/Commands/UIAction.h"
#include "SSubobjectEditor.h"
#include "SubobjectEditorMenuContext.h"
#include "ToolMenus.h"
#else
#include "Styling/AppStyle.h"
#include "Widgets/Input/SHyperlink.h"
#include "Widgets/SNullWidget.h"
#endif

#define LOCTEXT_NAMESPACE "CSSubobjectEditorCustomization"

namespace
{
	// UnrealSharp declares default components through SCS. The node's Blueprint
	// identifies the declaring class even when the component is a native type.
	const UCSBlueprint* GetManagedComponentBlueprint(const FSubobjectData& Data)
	{
		// HasValidSocket checks whether this subobject has an SCS node.
		return Data.HasValidSocket() ? Cast<UCSBlueprint>(Data.GetBlueprint()) : nullptr;
	}

	const UCSClass* GetComponentSourceClass(const UCSBlueprint& Blueprint, FName VariableName, FString& OutPropertyName)
	{
		const UCSClass* SourceClass = Cast<UCSClass>(Blueprint.GeneratedClass);
		if (!IsValid(SourceClass) || !SourceClass->HasManagedTypeDefinition())
		{
			return nullptr;
		}

		// SCS node names come from reflection data. Use the C# name for Roslyn.
		const TSharedPtr<FCSClassReflectionData> ReflectionData = SourceClass->GetReflectionData<FCSClassReflectionData>();
		const FCSPropertyReflectionData* ComponentProperty = ReflectionData->Properties.FindByPredicate([VariableName](const FCSPropertyReflectionData& Property)
		{
			return Property.GetName() == VariableName && Property.InnerType.IsValid()
				&& Property.InnerType->PropertyType == ECSPropertyType::DefaultComponent;
		});
		if (!ComponentProperty)
		{
			return nullptr;
		}

		OutPropertyName = ComponentProperty->FieldName.GetSourceName();
		return SourceClass;
	}

	bool CanShowComponentSourceLinks()
	{
		return GUnrealEd && GUnrealEd->GetUnrealEdOptions()->IsCPPAllowed();
	}
}

#if UE_VERSION_OLDER_THAN(5, 7, 0)
void RegisterCSSubobjectSourceMenu(FToolMenuOwner Owner)
{
	// UE 5.6 has a component menu extension point, but no per-row widget extension.
	FToolMenuOwnerScoped OwnerScope(Owner);
	UToolMenu* Menu = UToolMenus::Get()->ExtendMenu("Kismet.SubobjectEditorContextMenu");
	FToolMenuSection& Section = Menu->FindOrAddSection("UnrealSharpComponentSource");
	Section.AddDynamicEntry("UnrealSharpComponentSourceEntry", FNewToolMenuSectionDelegate::CreateLambda([](FToolMenuSection& InSection)
	{
		const USubobjectEditorMenuContext* Context = InSection.FindContext<USubobjectEditorMenuContext>();
		const TSharedPtr<SSubobjectEditor> Editor = Context ? Context->SubobjectEditor.Pin() : nullptr;
		if (!Editor || !CanShowComponentSourceLinks())
		{
			return;
		}

		const TArray<FSubobjectDataHandle> Selection = Editor->GetSelectedHandles();
		const FSubobjectData* Data = Selection.Num() == 1 ? Selection[0].GetData() : nullptr;
		const UCSBlueprint* Blueprint = Data ? GetManagedComponentBlueprint(*Data) : nullptr;
		FString PropertyName;
		const UCSClass* SourceClass = Blueprint ? GetComponentSourceClass(*Blueprint, Data->GetVariableName(), PropertyName) : nullptr;
		if (!SourceClass)
		{
			return;
		}

		const TWeakObjectPtr<const UClass> WeakClass(SourceClass);
		InSection.AddMenuEntry(
			"UnrealSharp.OpenComponentSource",
			LOCTEXT("OpenComponentSource", "Open C# Source"),
			LOCTEXT("OpenComponentSourceTooltip", "Open the C# declaration of this component."),
			FSourceCodeNavigation::GetOpenSourceCodeIDEIcon(),
			FUIAction(FExecuteAction::CreateLambda([WeakClass, PropertyName = MoveTemp(PropertyName)]()
			{
				FCSSourceCodeNavigation::OpenProperty(WeakClass.Get(), PropertyName);
			})));
	}));
}
#else
#if UE_VERSION_OLDER_THAN(5, 8, 0)
TSharedPtr<SWidget> FCSSubobjectEditorCustomization::GetControlsWidget(const FSubobjectData& Data) const
#else
TSharedPtr<SWidget> FCSSubobjectEditorCustomization::GetControlsWidget(TSharedRef<SSubobjectEditor>&, const FSubobjectData& Data) const
#endif
{
	const UCSBlueprint* Blueprint = GetManagedComponentBlueprint(Data);
	if (!Blueprint)
	{
		return nullptr;
	}

	FString PropertyName;
	const UCSClass* SourceClass = GetComponentSourceClass(*Blueprint, Data.GetVariableName(), PropertyName);
	if (!SourceClass)
	{
		return SNullWidget::NullWidget;
	}

	TWeakObjectPtr<const UClass> WeakClass(SourceClass);
	return SNew(SHyperlink)
		.Tag(TEXT("UnrealSharp.EditInCSharp"))
		.Style(FAppStyle::Get(), "Common.GotoNativeCodeHyperlink")
		.Text(LOCTEXT("EditInCSharp", "Edit in C#"))
		.ToolTipText(FText::Format(LOCTEXT("OpenSourceTooltip", "Open the C# declaration in {0}"), FSourceCodeNavigation::GetSelectedSourceCodeIDE()))
		.Visibility_Lambda([]()
		{
			return CanShowComponentSourceLinks() ? EVisibility::Visible : EVisibility::Collapsed;
		})
		.IsEnabled_Lambda([WeakClass]() { return WeakClass.IsValid(); })
		.OnNavigate_Lambda([WeakClass, PropertyName = MoveTemp(PropertyName)]()
		{
			FCSSourceCodeNavigation::OpenProperty(WeakClass.Get(), PropertyName);
		});
}
#endif

#undef LOCTEXT_NAMESPACE
