"""Render reviewable, vault-scoped Azure prerequisites. Does not connect to or mutate Azure."""
import argparse
import json
from pathlib import Path
import uuid

import azure_credentials as credentials
import preview

DELEGATOR = '8b54135c-b56d-4d72-a534-26097cfdc8d8'


def render(subscription, resource_group, vault, principal, output):
    subscription, principal = str(uuid.UUID(subscription)), str(uuid.UUID(principal))
    request = {'target': {'subscriptionId': subscription, 'resourceGroup': resource_group}}
    import re
    preview.require(re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_-]{0,79}', resource_group), 'Invalid preview resource group.')
    scope = credentials.vault_id(request, vault)
    role = preview.read_json(preview.ROOT / 'deploy/preview/azure/credential-slot-role.json')
    role_id = str(uuid.uuid5(uuid.NAMESPACE_URL, scope + '/credential-slot-role'))
    role['AssignableScopes'] = [scope.split('/providers/')[0]]
    definition = {'properties': {'roleName': role['Name'], 'description': role['Description'], 'type': 'CustomRole',
        'assignableScopes': role['AssignableScopes'], 'permissions': [{key[0].lower() + key[1:]: role[key]
            for key in ('Actions', 'NotActions', 'DataActions', 'NotDataActions')}]}}
    output.mkdir(parents=True, exist_ok=True)
    (output / 'credential-slot-role.json').write_text(json.dumps(definition, indent=2) + '\n')
    definitions = '/subscriptions/' + subscription + '/providers/Microsoft.Authorization/roleDefinitions/'
    conditions = []
    for operation, source in (('write', 'Request'), ('delete', 'Resource')):
        conditions.append("((!(ActionMatches{'Microsoft.Authorization/roleAssignments/" + operation + "'})) OR ("
                          + '@' + source + '[Microsoft.Authorization/roleAssignments:RoleDefinitionId] GuidEquals ' + credentials.OFFICER
                          + " AND @" + source + "[Microsoft.Authorization/roleAssignments:PrincipalType] StringEqualsIgnoreCase 'ServicePrincipal'))")
    # Azure CLI `role definition create` generates a new GUID even if JSON has
    # Id. An explicit ARM PUT keeps definition and dependent assignments stable.
    assignments = [{'body': 'credential-slot-role.json', 'url': 'https://management.azure.com' + role['AssignableScopes'][0]
                    + '/providers/Microsoft.Authorization/roleDefinitions/' + role_id + '?api-version=2022-04-01'}]
    for name, definition in (('slots', role_id), ('delegation', DELEGATOR)):
        assignment = str(uuid.uuid5(uuid.NAMESPACE_URL, scope + '/' + principal + '/' + definition))
        properties = {'principalId': principal, 'principalType': 'ServicePrincipal', 'roleDefinitionId': definitions + definition}
        if name == 'delegation':
            properties.update(conditionVersion='2.0', condition=' AND '.join(conditions))
        path = output / (name + '-assignment.json')
        path.write_text(json.dumps({'properties': properties}, indent=2) + '\n')
        assignments.append({'body': path.name, 'url': 'https://management.azure.com' + scope
                            + '/providers/Microsoft.Authorization/roleAssignments/' + assignment + '?api-version=2022-04-01'})
    (output / 'operations.json').write_text(json.dumps(assignments, indent=2) + '\n')
    return assignments


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('subscription', 'resource-group', 'vault', 'principal-id'):
        parser.add_argument('--' + name, required=True)
    parser.add_argument('--output', required=True, type=Path)
    args = parser.parse_args()
    render(args.subscription, args.resource_group, args.vault, args.principal_id, args.output)
    print('Rendered credential-slot-role.json, slots-assignment.json, delegation-assignment.json and operations.json. No Azure changes were made.')


if __name__ == '__main__':
    main()
