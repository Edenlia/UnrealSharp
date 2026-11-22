#include "CSBindsRegistry.h"
#include "CSManager.h"
#include "Types/CSEnum.h"

DECLARE_UNREALSHARP_BINDER(Bind_UEnum)
{
	FGCHandleIntPtr GetManagedEnumType(UEnum* ScriptEnum)
	{
		if (const UCSEnum* CSEnum = Cast<UCSEnum>(ScriptEnum); CSEnum != nullptr)
		{
			return CSEnum->GetManagedTypeDefinition()->GetTypeGCHandle()->GetHandle();
		}

		const UCSManagedAssembly* Assembly = UCSManager::Get().FindOwningAssembly(ScriptEnum);
		if (Assembly == nullptr)
		{
			return FGCHandleIntPtr();
		}

		const FCSFieldName FieldName = FCSFieldName::FromNativeBase(ScriptEnum);
		const TSharedPtr<FCSManagedTypeDefinition> Info = Assembly->FindManagedTypeDefinition(FieldName);
		if (!Info.IsValid())
		{
			return FGCHandleIntPtr();
		}

		// A native enum has no managed type when its wrapper was not generated.
		const TSharedPtr<FGCHandle> TypeHandle = Info->GetTypeGCHandle();
		return TypeHandle.IsValid() ? TypeHandle->GetHandle() : FGCHandleIntPtr();
	}
	
	BIND_UNREALSHARP_FUNCTION(GetManagedEnumType)
}
