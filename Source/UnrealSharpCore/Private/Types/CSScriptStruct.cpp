#include "Types/CSScriptStruct.h"

#if WITH_EDITOR
#include "Engine/DataTable.h"
#include "StructUtils/StructUtilsTypes.h"
#include "UObject/FieldIterator.h"
#include "UObject/UObjectIterator.h"
#include "UObject/UnrealType.h"

namespace
{
	// First pass of FStructUtilsEditorModule::PreChange: StructUtils values (instanced structs, instanced struct
	// containers, property bags) holding the struct are pointed at the layout snapshot that still describes their
	// memory. The post-change broadcast at the end of hot reload runs the second pass and migrates them.
	void PointStructUtilsValuesAtSnapshot(const UUserDefinedStruct* LayoutSnapshot)
	{
		// Collects nothing; visiting makes each value's AddStructReferencedObjects run.
		class FVisitorReferenceCollector : public FReferenceCollector
		{
		public:
			virtual bool IsIgnoringArchetypeRef() const override { return false; }
			virtual bool IsIgnoringTransient() const override { return false; }
			virtual void HandleObjectReference(UObject*& Object, const UObject* ReferencingObject, const FProperty* ReferencingProperty) override {}
		};

		FVisitorReferenceCollector Collector;
		UE::StructUtils::Private::FStructureToReinstantiateScope ReinstantiateScope(LayoutSnapshot);

		for (TObjectIterator<UObject> It; It; ++It)
		{
			UE::StructUtils::Private::FCurrentReinstantiationOuterObjectScope OuterScope(*It);
			Collector.AddPropertyReferencesWithStructARO(It->GetClass(), *It);
		}

		for (TObjectIterator<UClass> It; It; ++It)
		{
			UClass* Class = *It;
			if (void* SparseData = const_cast<void*>(Class->GetSparseClassData(EGetSparseClassDataMethod::ReturnIfNull)))
			{
				UE::StructUtils::Private::FCurrentReinstantiationOuterObjectScope OuterScope(Class);
				Collector.AddPropertyReferencesWithStructARO(Class->GetSparseClassDataStruct(), SparseData);
			}

			if (UObject* DefaultObject = Class->GetDefaultObject(false))
			{
				UE::StructUtils::Private::FCurrentReinstantiationOuterObjectScope OuterScope(DefaultObject);
				Collector.AddPropertyReferencesWithStructARO(Class, DefaultObject);
			}
		}
	}
}

void UCSScriptStruct::PrepareForRecompile(TArray<TSharedPtr<FCSManagedTypeDefinition>>& OutManagedOwners)
{
	if (GetStructureSize() == 0)
	{
		return;
	}

	// Data tables are not change listeners; FStructureEditorUtils::BroadcastPreChange serializes their rows with the
	// old layout directly. The post-change broadcast at the end of hot reload restores them with the new layout.
	for (TObjectIterator<UDataTable> It; It; ++It)
	{
		if (It->RowStruct == this)
		{
			It->CleanBeforeStructChange();
		}
	}

	// Existing properties must retain the old layout while their owners are reinstanced.
	const FName DuplicateName = MakeUniqueObjectName(GetTransientPackage(), GetClass(),
		*FString::Printf(TEXT("STRUCT_REINST_%s"), *GetName()));
	TGuardValue DuplicatingGuard(GIsDuplicatingClassForReinstancing, true);
	UCSScriptStruct* Duplicate = CastChecked<UCSScriptStruct>(StaticDuplicateObject(this, GetTransientPackage(), DuplicateName, ~RF_Transactional));
	// Managed definitions are rooted, but their temporary layout snapshots must not be.
	Duplicate->RemoveFromRoot();
	Duplicate->Guid = Guid;
	Duplicate->PrimaryStruct = this;
	Duplicate->Status = UDSS_Duplicate;
	Duplicate->SetFlags(RF_Transient);
	Duplicate->Bind();
	Duplicate->StaticLink(true);
	Duplicate->DefaultStructInstance.Recreate(Duplicate);
	Duplicate->CopyScriptStruct(Duplicate->DefaultStructInstance.GetStructMemory(), GetDefaultInstance());

	PointStructUtilsValuesAtSnapshot(Duplicate);

	TSet<UStruct*> Owners;
	for (TAllFieldsIterator<FStructProperty> It(RF_NoFlags); It; ++It)
	{
		FStructProperty* Property = *It;
		if (Property->Struct == this)
		{
			Property->Struct = Duplicate;
			Owners.Add(Property->GetOwnerStruct());
		}
	}

	for (UStruct* Owner : Owners)
	{
		Owner->CollectBytecodeAndPropertyReferencedObjects();

		// A parameter belongs to its function; the managed type to rebuild is the function's class.
		UObject* OwnerType = Owner->IsA<UFunction>() ? static_cast<UObject*>(Owner->GetOwnerClass()) : Owner;
		const UUserDefinedStruct* OwnerStruct = Cast<UUserDefinedStruct>(OwnerType);
		if (OwnerStruct && OwnerStruct->Status == UDSS_Duplicate)
		{
			continue;
		}

		ICSManagedTypeInterface* ManagedOwner = Cast<ICSManagedTypeInterface>(OwnerType);
		if (ManagedOwner && ManagedOwner->HasManagedTypeDefinition())
		{
			OutManagedOwners.AddUnique(ManagedOwner->GetManagedTypeDefinition());
		}
	}
}
#endif

void UCSScriptStruct::Initialize()
{
#if WITH_EDITOR
	PrimaryStruct = this;
#endif
	
	InitializeStructDefaults();
	UpdateStructFlags();
}

void UCSScriptStruct::InitializeStructDefaults()
{
	const SIZE_T Size = FMath::Max(GetStructureSize(), 1);
	const SIZE_T Alignment = GetMinAlignment();
	StructDefaults = MakeUnique<uint8[]>(Size + Alignment - 1);
	uint8* Defaults = Align(StructDefaults.Get(), Alignment);
	
	InitializeStructIgnoreDefaults(Defaults);
	
	GetManagedCallbacks().InitializeStructure(GetTypeGCHandle()->GetHandle(), Defaults);
	
	DefaultStructInstance = FUserStructOnScopeIgnoreDefaults(this, Defaults);
	DefaultStructInstance.SetPackage(GetOutermost());
}
